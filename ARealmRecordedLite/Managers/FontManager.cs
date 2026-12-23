using Dalamud.Interface.ManagedFontAtlas;

namespace ARealmRecordedLite.Managers;

public static class FontManager
{
    private const float UiFontSizePx = 20f;

    private static IFontHandle? uiFont;

    public static IFontHandle? UIFont => uiFont;

    internal static void Init()
    {
        uiFont?.Dispose();
        uiFont = Service.UiBuilder.FontAtlas.NewDelegateFontHandle(e =>
        {
            e.OnPreBuild(tk =>
            {
                var defaultFont = tk.AddDalamudDefaultFont(UiFontSizePx);
                tk.AddFontAwesomeIconFont(new()
                {
                    SizePx     = UiFontSizePx,
                    PixelSnapH = true,
                    MergeFont  = defaultFont,
                });
            });
        });
    }

    internal static void Uninit()
    {
        uiFont?.Dispose();
        uiFont = null;
    }
}
