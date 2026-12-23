using System;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using ARealmRecordedLite.Managers;
using ARealmRecordedLite.Utilities;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Config;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Dalamud.Bindings.ImGui;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace ARealmRecordedLite.Windows;

public unsafe partial class ReplayListWindow : Window
{
    private const ImGuiWindowFlags FLAGS_WINDOW =
        ImGuiWindowFlags.NoDecoration    |
        ImGuiWindowFlags.NoMove          |
        ImGuiWindowFlags.NoSavedSettings |
        ImGuiWindowFlags.NoTitleBar;

    public static AtkUnitBase* ContentsReplaySetting => GetAddonByName("ContentsReplaySetting");
    
    public ReplayListWindow() : base("ReplayListWindow##DailyRoutines", FLAGS_WINDOW)
    {
        Service.AddonLifecycle.RegisterListener(AddonEvent.PostSetup,   "ContentsReplaySetting", OnAddon);
        Service.AddonLifecycle.RegisterListener(AddonEvent.PreFinalize, "ContentsReplaySetting", OnAddon);
        if (IsAddonAndNodesReady(ContentsReplaySetting)) OnAddon(AddonEvent.PostSetup, null);
    }

    private static bool   NeedSort      = true;
    private static int    EditingReplay = -1;
    private static string EditingName   = string.Empty;
    private static string SearchFilter  = string.Empty;
    private static bool   ShowPluginSettings;

    private static readonly Regex DisplayNameRegex = MyRegex();

    public override void Draw()
    {
        var addon = ContentsReplaySetting;
        var agent = AgentModule.Instance()->GetAgentByInternalId(AgentId.ContentsReplaySetting);

        if (agent == null || addon == null)
        {
            IsOpen = false;
            return;
        }

        if (!addon->IsVisible || (addon->Flags198 & 512) == 0) return;

        var addonW = addon->RootNode->GetWidth() * addon->Scale;
        ImGui.SetWindowPos(new Vector2(addon->X + addonW, addon->Y) + ImGuiHelpers.MainViewport.Pos);
        ImGui.SetWindowSize(new(500f * ImGuiHelpers.GlobalScale, addon->GetScaledHeight(true)));

        var refresh = ImGui.Button(FontAwesomeIcon.SyncAlt.ToIconString());
        ImGuiOm.TooltipHover("刷新列表");

        var ready = ReplayFileManager.TryLoadReplayList(refresh);
        if (!ready || refresh)
        {
            EditingReplay = -1;
            NeedSort      = true;
        }

        ImGui.SameLine();
        if (ImGui.Button(FontAwesomeIcon.FolderOpen.ToIconString()))
            ReplayFileManager.OpenReplayFolder();
        ImGuiOm.TooltipHover("打开回放文件目录");

        ImGui.SameLine();
        using (ImRaii.Disabled(!ready))
        {
            if (ImGui.Button(FontAwesomeIcon.FileArchive.ToIconString()))
            {
                ReplayFileManager.ArchiveReplays();
                NeedSort = true;
            }
        }
        ImGuiOm.TooltipHover("存档不可播放的录像");

        ImGui.SameLine();
        if (ImGui.Button(FontAwesomeIcon.Cog.ToIconString()))
            ShowPluginSettings ^= true;
        ImGuiOm.TooltipHover("设置");

        if (!ShowPluginSettings)
        {
            ImGui.SameLine();
            var hasFilter  = !string.IsNullOrEmpty(SearchFilter);
            var clearWidth = hasFilter ? ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X : 0f;
            ImGui.SetNextItemWidth(MathF.Max(80f * ImGuiHelpers.GlobalScale, ImGui.GetContentRegionAvail().X - clearWidth));
            if (ImGui.InputTextWithHint("##SearchFilter", "搜索名称 / 副本...", ref SearchFilter, 128))
                EditingReplay = -1;

            if (hasFilter)
            {
                ImGui.SameLine();
                if (ImGui.Button(FontAwesomeIcon.Times.ToIconString()))
                {
                    SearchFilter  = string.Empty;
                    EditingReplay = -1;
                }
                ImGuiOm.TooltipHover("清空搜索");
            }
        }

        if (Service.GameConfig.UiConfig.TryGetBool(nameof(UiConfigOption.ContentsReplayEnable), out var b) && !b)
        {
            if (ImGui.Button("任务记录禁用中, 点击开启", new Vector2(ImGui.GetContentRegionAvail().X, 0)))
                Service.GameConfig.UiConfig.Set(nameof(UiConfigOption.ContentsReplayEnable), true);
        }

        if (ShowPluginSettings)
            DrawSetting();
        else if (ready)
            DrawReplaysTable();
        else
            ImGui.TextDisabled("正在加载录像列表...");
    }

    public static void DrawReplaysTable()
    {
        var agent = AgentModule.Instance()->GetAgentByInternalId(AgentId.ContentsReplaySetting);

        using var table = ImRaii.Table("ReplaysTable", 2, ImGuiTableFlags.Sortable     | ImGuiTableFlags.BordersInnerV  |
                                                          ImGuiTableFlags.BordersOuter | ImGuiTableFlags.SizingFixedFit |
                                                          ImGuiTableFlags.ScrollY);
        if (!table) return;

        ImGui.TableSetupScrollFreeze(0, 1);

        ImGui.TableSetupColumn("日期", ImGuiTableColumnFlags.PreferSortDescending);
        ImGui.TableSetupColumn("名称", ImGuiTableColumnFlags.WidthStretch);

        ImGui.TableHeadersRow();

        var sortSpecs = ImGui.TableGetSortSpecs();
        if (sortSpecs.SpecsDirty || NeedSort || ImGui.IsWindowAppearing())
        {
            if (sortSpecs.Specs.ColumnIndex == 0)
                ReplayFileManager.ReplayList = sortSpecs.Specs.SortDirection == ImGuiSortDirection.Ascending
                                      ?
                                      [
                                          .. ReplayFileManager.ReplayList.OrderByDescending(t => t.Item2.ReplayHeader.IsPlayable)
                                                 .ThenBy(t => t.Item2.ReplayHeader.Timestamp)
                                      ]
                                      :
                                      [
                                          .. ReplayFileManager.ReplayList.OrderByDescending(t => t.Item2.ReplayHeader.IsPlayable)
                                                 .ThenByDescending(t => t.Item2.ReplayHeader.Timestamp)
                                      ];
            else
                ReplayFileManager.ReplayList = sortSpecs.Specs.SortDirection == ImGuiSortDirection.Ascending
                                      ? [.. ReplayFileManager.ReplayList.OrderByDescending(t => t.Item2.ReplayHeader.IsPlayable).ThenBy(t => t.Item1.Name)]
                                      : [.. ReplayFileManager.ReplayList.OrderByDescending(t => t.Item2.ReplayHeader.IsPlayable).ThenByDescending(t => t.Item1.Name)];

            sortSpecs.SpecsDirty = false;
            NeedSort             = false;
        }

        var keyword       = SearchFilter.Trim();
        var cfcSheet      = Service.Data.GetExcelSheet<ContentFinderCondition>();
        var currentCidHex = Service.PlayerState.ContentId != 0 ? $"{Service.PlayerState.ContentId:X16}" : string.Empty;

        for (var i = 0; i < ReplayFileManager.ReplayList.Count; i++)
        {
            var (file, replay) = ReplayFileManager.ReplayList[i];
            var header         = replay.ReplayHeader;
            var path           = file.FullName;
            var fileName       = file.Name;
            var isPlayable     = header.IsPlayable;

            if (!TryResolveDisplayName(file, header, cfcSheet, currentCidHex, out var displayName, out var editName, out var isAltSlot))
                continue;

            if (!MatchesSearch(keyword, displayName, fileName, isAltSlot, header, cfcSheet))
                continue;

            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            using (ImRaii.Disabled(!isPlayable))
                ImGui.TextUnformatted(DateTimeOffset.FromUnixTimeSeconds(header.Timestamp).LocalDateTime.ToString("g"));

            ImGui.TableNextColumn();
            if (EditingReplay != i)
            {
                using (ImRaii.PushColor(ImGuiCol.Text, ImGui.GetColorU32(ImGuiCol.TextDisabled), !isPlayable))
                {
                    if (ImGui.Selectable($"{displayName}##{path}",
                                         path                         == ReplayFileManager.LastSelectedReplay &&
                                         *(byte*)((nint)agent + 0x2C) == 100,
                                         ImGuiSelectableFlags.SpanAllColumns))
                        ReplayFileManager.SetDutyRecorderMenuSelection((nint)agent, path, header);
                }

                if (header.IsCurrentFormatVersion && ImGui.IsItemHovered())
                {
                    var (pulls, longestPull) = replay.GetPullInfo();

                    using (ImRaii.Tooltip())
                    using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, Vector2.Zero))
                    {
                        ImGui.TextUnformatted($"任务: {header.ContentFinderCondition?.Name.ToString() ?? "未知任务"}");
                        if ((header.Info & 4) != 0)
                        {
                            ImGui.SameLine();
                            ImGui.TextUnformatted(" ");

                            ImGui.SameLine();
                            ImGui.TextColored(new Vector4(0, 1, 0, 1), FontAwesomeIcon.Check.ToIconString());
                        }

                        var foundPlayer = false;
                        var localJobId  = header.LocalPlayerClassJob?.RowId;
                        ImGui.TextUnformatted("小队:");
                        foreach (var row in header.ClassJobs.OrderBy(row => row.UIPriority))
                        {
                            if (!Service.Texture.TryGetFromGameIcon(new(62100 + row.RowId), out var texture)) continue;

                            ImGui.SameLine();
                            if (!foundPlayer && localJobId == row.RowId)
                            {
                                ImGui.TextUnformatted($"  [ ");

                                ImGui.SameLine();
                                ImGui.Image(texture.GetWrapOrEmpty().Handle, new(ImGui.GetTextLineHeightWithSpacing()));

                                ImGui.SameLine();
                                ImGui.TextUnformatted($" ]  ");

                                foundPlayer = true;
                            }
                            else { ImGui.Image(texture.GetWrapOrEmpty().Handle, new(ImGui.GetTextLineHeight())); }
                        }

                        ImGui.TextUnformatted($"长度: {new TimeSpan(0, 0, 0, 0, (int)header.DisplayedMS):hh':'mm':'ss}");
                        if (pulls > 1)
                        {
                            ImGui.TextUnformatted($"重试次数: {pulls}");
                            ImGui.TextUnformatted($"单次最久: {longestPull:hh':'mm':'ss}");
                        }
                    }
                }

                using (var context = ImRaii.ContextPopupItem($"ReplyContextMenu_{i}"))
                {
                    if (context)
                    {
                        for (byte j = 0; j < 3; j++)
                        {
                            if (!ImGui.Selectable($"复制到第 {j + 1} 槽")) continue;
                            ReplayFileManager.CopyReplayIntoSlot((nint)agent, file, header, j);
                            NeedSort = true;
                        }

                        if (ImGui.Selectable("删除"))
                        {
                            ReplayFileManager.DeleteReplay(file);
                            NeedSort = true;
                        }
                    }
                }

                if (!ImGui.IsItemHovered() || !ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) continue;

                EditingReplay = i;
                EditingName   = editName;
            }
            else
            {
                ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
                ImGui.InputText("##SetName", ref EditingName, 64, ImGuiInputTextFlags.AutoSelectAll);

                if (ImGui.IsWindowFocused() && !ImGui.IsAnyItemActive())
                    ImGui.SetKeyboardFocusHere(-1);

                if (!ImGui.IsItemDeactivated()) continue;

                EditingReplay = -1;

                if (ImGui.IsItemDeactivatedAfterEdit())
                    ReplayFileManager.RenameReplay(file, EditingName);
            }
        }
    }

    private static bool TryResolveDisplayName(
        FileInfo                           file,
        in FFXIVReplay.Header              header,
        ExcelSheet<ContentFinderCondition> cfcSheet,
        string                             currentCidHex,
        out string                         displayName,
        out string                         editName,
        out bool                           isAltSlot)
    {
        var fileName = file.Name;

        if (file.Directory?.Name.Equals("replay", StringComparison.OrdinalIgnoreCase) == true &&
            NativeSlotRegex().Match(fileName) is { Success: true } slotMatch                  &&
            int.TryParse(slotMatch.Groups[2].Value, out var slotIndex)                        &&
            slotIndex is >= 0 and <= 2)
        {
            if (!string.IsNullOrEmpty(currentCidHex) &&
                slotMatch.Groups[1].Value.Equals(currentCidHex, StringComparison.OrdinalIgnoreCase))
            {
                displayName = string.Empty;
                editName    = string.Empty;
                isAltSlot   = false;
                return false;
            }

            var dutyName = header.IsCurrentFormatVersion
                               ? cfcSheet.GetRowOrDefault(header.ContentFinderConditionID)?.Name.ToString() ?? string.Empty
                               : string.Empty;

            displayName = $"{(string.IsNullOrEmpty(dutyName) ? "未命名录像" : dutyName)} [他号槽位 {slotIndex + 1}]";
            editName    = dutyName;
            isAltSlot   = true;
            return true;
        }

        editName    = fileName[..fileName.LastIndexOf('.')];
        displayName = DisplayNameRegex.Match(fileName) is { Success: true } match ? match.Groups[1].Value : editName;
        isAltSlot   = false;
        return true;
    }

    private static bool MatchesSearch(
        string                             keyword,
        string                             displayName,
        string                             fileName,
        bool                               isAltSlot,
        in FFXIVReplay.Header              header,
        ExcelSheet<ContentFinderCondition> cfcSheet)
    {
        if (string.IsNullOrEmpty(keyword)) return true;

        if (displayName.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
            (!isAltSlot && fileName.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
            return true;

        if (isAltSlot || !header.IsCurrentFormatVersion) return false;

        var dutyName = cfcSheet.GetRowOrDefault(header.ContentFinderConditionID)?.Name.ToString();
        return !string.IsNullOrEmpty(dutyName) && dutyName.Contains(keyword, StringComparison.OrdinalIgnoreCase);
    }

    public static void DrawSetting()
    {
        var save = false;

        save |= ImGui.Checkbox("在服务器信息栏显示录像图标", ref Service.Config.EnableRecordingIcon);
        save |= ImGui.InputInt("最大自动保存文件数", ref Service.Config.MaxAutoRenamedReplays);
        save |= ImGui.InputInt("最大回收站文件数",  ref Service.Config.MaxDeletedReplays);

        if (save)
            Service.Config.Save();
    }

    private void OnAddon(AddonEvent type, AddonArgs? args)
    {
        switch (type)
        {
            case AddonEvent.PostSetup:
                IsOpen = true;
                break;
            case AddonEvent.PreFinalize:
                IsOpen             = false;
                EditingReplay      = -1;
                SearchFilter       = string.Empty;
                ShowPluginSettings = false;
                break;
        }
    }

    public void Dispose() => Service.AddonLifecycle.UnregisterListener(OnAddon);
    
    [GeneratedRegex("(.+)[ _]\\d{4}\\.")]
    private static partial Regex MyRegex();

    [GeneratedRegex("^FFXIV_([0-9A-Fa-f]{16})_(\\d{3})\\.dat$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NativeSlotRegex();
}

