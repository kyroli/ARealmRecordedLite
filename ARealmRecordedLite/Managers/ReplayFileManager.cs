using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using Microsoft.Win32.SafeHandles;

namespace ARealmRecordedLite.Managers;

public unsafe partial class ReplayFileManager
{
    private const uint   FsctlSetCompression      = 0x0009C040;
    private const ushort CompressionFormatDefault = 1;

    public static List<(FileInfo, FFXIVReplay)> ReplayList
    {
        get => replayList ?? [];
        set => replayList = value;
    }

    public static string?            LastSelectedReplay { get; set; }
    public static FFXIVReplay.Header LastSelectedHeader { get; set; }

    public static string ReplayFolder      => Path.Join(Framework.Instance()->UserPathString, "replay");
    public static string AutoRenamedFolder => Path.Join(ReplayFolder,                         "autorenamed");
    public static string DeletedFolder     => Path.Join(ReplayFolder,                         "deleted");
    public static string ArchiveZip        => Path.Join(ReplayFolder,                         "archive.zip");

    private static List<(FileInfo, FFXIVReplay)>?       replayList;
    private static Task<List<(FileInfo, FFXIVReplay)>>? replayScan;
    private static CancellationTokenSource?             replayScanCancellation;
    private static bool                                 IsDisposed;
    private static bool                                 WasRecording;
    private static ulong                                RecordingContentId;
    private static string                               RecordingTitle = string.Empty;
    private static FFXIVReplay.Header                   RecordingHeader;

    internal static void Init()
    {
        IsDisposed = false;
        ContentsReplayModule.SetSavedReplayCIDs(Service.PlayerState.ContentId);

        if (ContentsReplayModule.Instance()->InPlayback && ContentsReplayModule.Instance()->FileStream != nint.Zero &&
            *(long*)ContentsReplayModule.Instance()->FileStream                                        == 0)
            ReplayManager.LoadReplay(Service.Config.LastLoadedReplay);
    }

    internal static void Uninit()
    {
        IsDisposed = true;
        CancelReplayScan();

        if (ContentsReplayModule.Instance() == null) return;
        ContentsReplayModule.SetSavedReplayCIDs(0);
    }

    public static string GetReplaySlotName(int slot) => $"FFXIV_{Service.PlayerState.ContentId:X16}_{slot:D3}.dat";

    public static void UpdateAutoRename()
    {
        switch (ContentsReplayModule.Instance()->IsRecording)
        {
            case true when !WasRecording:
                WasRecording       = true;
                RecordingContentId = Service.PlayerState.ContentId;
                RecordingTitle     = ContentsReplayModule.Instance()->ContentTitle.ToString();
                RecordingHeader    = ContentsReplayModule.Instance()->ReplayHeader;
                break;
            case false when WasRecording:
                WasRecording = false;
                var contentId = RecordingContentId;
                var title     = RecordingTitle;
                var header    = RecordingHeader;
                Service.Framework.RunOnTick(() =>
                {
                    if (IsDisposed) return;

                    AutoRenameReplay(contentId, title, header);
                    if (Service.PlayerState.ContentId == contentId)
                        ContentsReplayModule.SetSavedReplayCIDs(contentId);
                }, TimeSpan.Zero, 30);
                break;
        }
    }

    public static FFXIVReplay* ReadReplay(string path)
    {
        var ptr       = nint.Zero;
        var allocated = false;

        try
        {
            using var fs      = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var       minSize = sizeof(FFXIVReplay.Header) + sizeof(FFXIVReplay.ChapterArray);
            if (fs.Length < minSize || fs.Length > int.MaxValue)
                return null;

            var length = (int)fs.Length;
            ptr       = Marshal.AllocHGlobal(length);
            allocated = true;

            fs.ReadExactly(new Span<byte>((void*)ptr, length));

            var replay = (FFXIVReplay*)ptr;
            if (!replay->ReplayHeader.IsValid || replay->ReplayChapters.Length is < 0 or > 64)
            {
                Marshal.FreeHGlobal(ptr);
                return null;
            }
        }
        catch (Exception e)
        {
            Service.Log.Error(e, $"无法读取回放: {path}");

            if (allocated)
            {
                Marshal.FreeHGlobal(ptr);
                ptr = nint.Zero;
            }
        }

        return (FFXIVReplay*)ptr;
    }

    public static FFXIVReplay? ReadReplayHeaderAndChapters(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            FFXIVReplay replay = default;
            var bytes = new Span<byte>(&replay, sizeof(FFXIVReplay.Header) + sizeof(FFXIVReplay.ChapterArray));
            if (fs.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) != bytes.Length)
                return null;

            if (replay.ReplayChapters.Length is < 0 or > 64)
                return null;

            return replay;
        }
        catch (Exception e)
        {
            Service.Log.Error(e, $"无法读取回放 {path}");
            return null;
        }
    }

    public static bool TryLoadReplayList(bool refresh)
    {
        if (refresh)
            CancelReplayScan();

        if (replayScan == null)
        {
            if (!refresh && replayList != null) return true;

            var replayFolder       = ReplayFolder;
            var autoRenamedFolder  = AutoRenamedFolder;
            var autoRename         = Service.Config.MaxAutoRenamedReplays > 0;
            replayScanCancellation = new();
            var token              = replayScanCancellation.Token;
            replayScan             = System.Threading.Tasks.Task.Run(() => ReadReplayList(replayFolder, autoRenamedFolder, autoRename, token), token);
        }

        if (!replayScan.IsCompleted) return false;

        var completedTask = replayScan;
        replayScanCancellation?.Dispose();
        replayScanCancellation = null;
        replayScan             = null;

        if (completedTask.IsCompletedSuccessfully)
            replayList = completedTask.Result;
        else if (completedTask.IsFaulted && completedTask.Exception != null)
            Service.Log.Error(completedTask.Exception, "后台读取录像列表失败");

        return true;
    }

    private static void CancelReplayScan()
    {
        replayScanCancellation?.Cancel();
        replayScanCancellation?.Dispose();
        replayScanCancellation = null;
        replayScan             = null;
    }

    private static void InvalidateReplayList()
    {
        CancelReplayScan();
        replayList = null;
    }

    public static List<(FileInfo, FFXIVReplay)> GetReplayList()
    {
        CancelReplayScan();
        return replayList = ReadReplayList(ReplayFolder, AutoRenamedFolder, Service.Config.MaxAutoRenamedReplays > 0);
    }

    private static List<(FileInfo, FFXIVReplay)> ReadReplayList(
        string            replayFolder,
        string            autoRenamedFolder,
        bool              autoRename,
        CancellationToken token = default)
    {
        try
        {
            var directory = new DirectoryInfo(replayFolder);
            if (!directory.Exists) return [];

            var renamedDirectory = new DirectoryInfo(autoRenamedFolder);
            if (!renamedDirectory.Exists)
            {
                if (autoRename)
                    renamedDirectory.Create();
                else
                    renamedDirectory = null;
            }

            var files = directory.EnumerateFiles().Concat(renamedDirectory?.EnumerateFiles() ?? []);
            return (from file in files.TakeWhile(_ => !token.IsCancellationRequested)
                    where file.Extension == ".dat"
                    let replay = ReadReplayHeaderAndChapters(file.FullName)
                    where replay is { ReplayHeader.IsValid: true }
                    select (file, replay.Value)
                   ).ToList();
        }
        catch
        {
            return [];
        }
    }

    public static void RenameReplay(FileInfo file, string name)
    {
        try
        {
            var cleanName = BannedFileCharactersRegex().Replace(name, string.Empty).Trim();
            if (string.IsNullOrEmpty(cleanName)) return;

            var oldPath     = file.FullName;
            var destination = Path.Combine(ReplayFolder, $"{cleanName}.dat");
            if (string.Equals(oldPath, destination, StringComparison.OrdinalIgnoreCase)) return;

            if (File.Exists(destination))
            {
                Service.Log.Warning($"重命名录像失败：目标文件已存在 ({cleanName}.dat)");
                return;
            }

            file.MoveTo(destination);

            if (string.Equals(LastSelectedReplay, oldPath, StringComparison.OrdinalIgnoreCase))
                LastSelectedReplay = destination;
        }
        catch (Exception e)
        {
            Service.Log.Error(e, "重命名录像失败");
        }
    }

    private static void AutoRenameReplay(ulong contentId, string title, FFXIVReplay.Header recordedHeader, int attempt = 0)
    {
        if (IsDisposed) return;

        if (Service.Config.MaxAutoRenamedReplays <= 0)
        {
            InvalidateReplayList();
            return;
        }

        try
        {
            if (contentId == 0 || !recordedHeader.IsValid) return;

            var replayFolder = ReplayFolder;
            for (var slot = 0; slot < 3; slot++)
            {
                var candidate = new FileInfo(Path.Combine(replayFolder, $"FFXIV_{contentId:X16}_{slot:D3}.dat"));
                if (!candidate.Exists) continue;

                FFXIVReplay.Header saved;
                using (var stream = candidate.Open(FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var bytes = new Span<byte>(&saved, sizeof(FFXIVReplay.Header));
                    if (stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) != bytes.Length) continue;

                    if (!saved.IsValid                                                            ||
                        saved.Timestamp                != recordedHeader.Timestamp                ||
                        saved.ContentFinderConditionID != recordedHeader.ContentFinderConditionID ||
                        saved.GameBuildNumber          != recordedHeader.GameBuildNumber          ||
                        saved.ReplayFormatVersion      != recordedHeader.ReplayFormatVersion)
                        continue;

                    if (saved.TotalMS <= 0 || saved.ReplayLength <= 0 ||
                        stream.Length < (long)sizeof(FFXIVReplay.Header) + sizeof(FFXIVReplay.ChapterArray) + saved.ReplayLength)
                        break;
                }

                FinishAutoRenameReplay(candidate, title, saved, contentId);
                return;
            }
        }
        catch (IOException e)
        {
            if (attempt >= 9)
            {
                Service.Log.Error(e, "重命名录像失败");
                return;
            }
        }
        catch (Exception e)
        {
            Service.Log.Error(e, "重命名录像失败");
            return;
        }

        if (attempt < 9)
            Service.Framework.RunOnTick(() => AutoRenameReplay(contentId, title, recordedHeader, attempt + 1), TimeSpan.Zero, 30);
        else
            Service.Log.Warning("未找到当前客户端已写入完成的录像文件，已跳过自动重命名");
    }

    private static void FinishAutoRenameReplay(FileInfo file, string title, FFXIVReplay.Header header, ulong contentId)
    {
        try
        {
            var autoRenamedFolder = AutoRenamedFolder;
            Directory.CreateDirectory(autoRenamedFolder);

            var cleanTitle  = BannedFileCharactersRegex().Replace(title, string.Empty).Trim();
            var name        = string.IsNullOrEmpty(cleanTitle)
                                  ? $"{DateTime.Now:yyyy.MM.dd HH.mm.ss}"
                                  : $"{cleanTitle} {DateTime.Now:yyyy.MM.dd HH.mm.ss}";
            var destination = Path.Combine(autoRenamedFolder, $"{name}.dat");
            file.MoveTo(destination);

            _ = System.Threading.Tasks.Task.Run(() => TryCompressNtfsFile(destination));

            var renamedFiles = new DirectoryInfo(autoRenamedFolder).GetFiles().Where(f => f.Extension == ".dat").ToList();
            while (renamedFiles.Count > Service.Config.MaxAutoRenamedReplays)
            {
                DeleteReplay(renamedFiles.OrderBy(f => f.CreationTime).First(), refreshList: false);
                renamedFiles = new DirectoryInfo(autoRenamedFolder).GetFiles().Where(f => f.Extension == ".dat").ToList();
            }

            InvalidateReplayList();

            var module = ContentsReplayModule.Instance();
            if (module == null || module->SavedReplayHeaders == null || Service.PlayerState.ContentId != contentId) return;

            for (var i = 0; i < 3; i++)
            {
                ref readonly var slotHeader = ref module->SavedReplayHeaders[i];
                if (slotHeader.Timestamp                != header.Timestamp ||
                    slotHeader.ContentFinderConditionID != header.ContentFinderConditionID) continue;

                module->SavedReplayHeaders[i] = new FFXIVReplay.Header();
                break;
            }
        }
        catch (Exception e)
        {
            Service.Log.Error(e, "重命名录像失败");
        }
    }

    public static void DeleteReplay(FileInfo file, bool refreshList = true)
    {
        try
        {
            if (Service.Config.MaxDeletedReplays > 0)
            {
                var deletedDirectory = new DirectoryInfo(DeletedFolder);
                if (!deletedDirectory.Exists)
                    deletedDirectory.Create();

                file.MoveTo(Path.Combine(DeletedFolder, file.Name), true);

                var deletedFiles = deletedDirectory.GetFiles().Where(f => f.Extension == ".dat").ToList();
                while (deletedFiles.Count > Service.Config.MaxDeletedReplays)
                {
                    deletedFiles.OrderBy(f => f.CreationTime).First().Delete();
                    deletedFiles = deletedDirectory.GetFiles().Where(f => f.Extension == ".dat").ToList();
                }
            }
            else
                file.Delete();

            if (refreshList)
                GetReplayList();
        }
        catch (Exception e)
        {
            Service.Log.Error(e, "删除录像失败");
        }
    }

    public static void ArchiveReplays()
    {
        var archivableReplays = ReplayList.Where(t => !t.Item2.ReplayHeader.IsPlayable && t.Item1.Directory?.Name == "replay").ToArray();
        if (archivableReplays.Length == 0) return;

        var restoreBackup = true;

        try
        {
            using (var zipFileStream = new FileStream(ArchiveZip, FileMode.OpenOrCreate))
            using (var zipFile = new ZipArchive(zipFileStream, ZipArchiveMode.Update))
            {
                var expectedEntryCount = zipFile.Entries.Count;
                if (expectedEntryCount > 0)
                {
                    var prevPosition = zipFileStream.Position;
                    zipFileStream.Position = 0;
                    using var zipBackupFileStream = new FileStream($"{ArchiveZip}.BACKUP", FileMode.Create);
                    zipFileStream.CopyTo(zipBackupFileStream);
                    zipFileStream.Position = prevPosition;
                }

                foreach (var (file, _) in archivableReplays)
                {
                    zipFile.CreateEntryFromFile(file.FullName, file.Name);
                    expectedEntryCount++;
                }

                if (zipFile.Entries.Count != expectedEntryCount)
                    throw new IOException(
                        $"Number of archived replays was unexpected (Expected: {expectedEntryCount}, Actual: {zipFile.Entries.Count}) after archiving, restoring backup!");
            }

            restoreBackup = false;

            foreach (var (file, _) in archivableReplays)
                file.Delete();
        }
        catch (Exception e)
        {
            if (restoreBackup)
                try
                {
                    using var zipBackupFileStream = new FileStream($"{ArchiveZip}.BACKUP", FileMode.Open);
                    using var zipFileStream       = new FileStream(ArchiveZip,             FileMode.Create);
                    zipBackupFileStream.CopyTo(zipFileStream);
                }
                catch
                {
                    // ignored
                }

            Service.Log.Error(e, "尝试归档录像时发生错误");
        }

        GetReplayList();
    }

    public static void SetDutyRecorderMenuSelection(nint agent, byte slot)
    {
        *(byte*)(agent + 0x2C) = slot;
        *(byte*)(agent + 0x2A) = 1;
        ReplayManager.DisplaySelectedDutyRecording(agent);
    }

    public static void SetDutyRecorderMenuSelection(nint agent, string path, FFXIVReplay.Header header)
    {
        header.LocalCID    = Service.PlayerState.ContentId;
        LastSelectedReplay = path;
        LastSelectedHeader = header;

        var prevHeader = ContentsReplayModule.Instance()->SavedReplayHeaders[0];
        ContentsReplayModule.Instance()->SavedReplayHeaders[0] = header;

        SetDutyRecorderMenuSelection(agent, 0);
        ContentsReplayModule.Instance()->SavedReplayHeaders[0] = prevHeader;

        *(byte*)(agent + 0x2C) = 100;
    }

    public static void CopyReplayIntoSlot(nint agent, FileInfo file, FFXIVReplay.Header header, byte slot)
    {
        if (slot > 2) return;

        try
        {
            file.CopyTo(Path.Combine(ReplayFolder, GetReplaySlotName(slot)), true);

            header.LocalCID = Service.PlayerState.ContentId;

            ContentsReplayModule.Instance()->SavedReplayHeaders[slot] = header;
            SetDutyRecorderMenuSelection(agent, slot);
            GetReplayList();
        }
        catch (Exception e)
        {
            Service.Log.Error(e, $"将录像复制到第 {slot + 1} 槽时发生错误");
        }
    }

    public static void OpenReplayFolder()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName        = ReplayFolder,
                UseShellExecute = true
            });
        }
        catch
        {
            // ignored
        }
    }

    private static void TryCompressNtfsFile(string path)
    {
        if (!OperatingSystem.IsWindows()) return;

        try
        {
            var fullPath = Path.GetFullPath(path);
            var root     = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(root)) return;

            var drive = new DriveInfo(root);
            if (!drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase)) return;

            if ((File.GetAttributes(fullPath) & FileAttributes.Compressed) != 0) return;

            using var handle = File.OpenHandle(fullPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            var       format = CompressionFormatDefault;
            DeviceIoControl(handle, FsctlSetCompression, ref format, sizeof(ushort), nint.Zero, 0, out _, nint.Zero);
        }
        catch (Exception e)
        {
            Service.Log.Debug(e, $"NTFS 透明压缩录像失败，已忽略: {path}");
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint           dwIoControlCode,
        ref ushort     lpInBuffer,
        uint           nInBufferSize,
        nint           lpOutBuffer,
        uint           nOutBufferSize,
        out uint       lpBytesReturned,
        nint           lpOverlapped);

    [GeneratedRegex("[\\\\\\/:\\*\\?\"\\<\\>\\|\u0000-\u001F]")]
    private static partial Regex BannedFileCharactersRegex();
}
