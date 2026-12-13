using System.Windows;
using System.Windows.Media;

namespace NvForge.UI.Theming;

public static class ThemePaletteManager
{
    public static void Apply(bool isDark)
    {
        if (Application.Current is null)
        {
            return;
        }

        ResourceDictionary resources = Application.Current.Resources;

        if (isDark)
        {
            SetBrush(resources, "NvCanvasBrush", 0xFF, 0x11, 0x13, 0x15);
            SetBrush(resources, "NvSidebarBrush", 0xFF, 0x14, 0x17, 0x1A);
            SetBrush(resources, "NvCardBrush", 0xFF, 0x17, 0x1A, 0x1E);
            SetBrush(resources, "NvCardInsetBrush", 0xFF, 0x12, 0x15, 0x18);
            SetBrush(resources, "NvBorderBrush", 0xFF, 0x26, 0x2B, 0x31);
            SetBrush(resources, "NvBorderSubtleBrush", 0xFF, 0x1E, 0x22, 0x28);
            SetBrush(resources, "NvAccentBrush", 0xFF, 0x76, 0xB9, 0x00);
            SetBrush(resources, "NvAccentTintBrush", 0x1A, 0x76, 0xB9, 0x00);
            SetBrush(resources, "NvNavHoverBrush", 0x12, 0xFF, 0xFF, 0xFF);
            SetBrush(resources, "NvNavActiveBrush", 0x18, 0xFF, 0xFF, 0xFF);
            SetBrush(resources, "NvTrackBrush", 0xFF, 0x23, 0x28, 0x30);
            SetBrush(resources, "NvChartGridBrush", 0xFF, 0x20, 0x25, 0x2C);
            SetBrush(resources, "NvStatusOkBrush", 0xFF, 0x10, 0xB9, 0x81);
            SetBrush(resources, "NvStatusWarnBrush", 0xFF, 0xF5, 0x9E, 0x0B);
            SetBrush(resources, "NvStatusInfoBrush", 0xFF, 0x38, 0xBD, 0xF8);
            SetBrush(resources, "NvStatusErrorBrush", 0xFF, 0xEF, 0x44, 0x44);
            SetBrush(resources, "NvStatusLabBrush", 0xFF, 0xA7, 0x8B, 0xFA);
            SetBrush(resources, "NvTextMutedBrush", 0xFF, 0x8B, 0x94, 0x9E);
        }
        else
        {
            SetBrush(resources, "NvCanvasBrush", 0xFF, 0xF3, 0xF5, 0xF8);
            SetBrush(resources, "NvSidebarBrush", 0xFF, 0xEC, 0xEF, 0xF3);
            SetBrush(resources, "NvCardBrush", 0xFF, 0xFF, 0xFF, 0xFF);
            SetBrush(resources, "NvCardInsetBrush", 0xFF, 0xF7, 0xF9, 0xFB);
            SetBrush(resources, "NvBorderBrush", 0xFF, 0xD8, 0xDE, 0xE6);
            SetBrush(resources, "NvBorderSubtleBrush", 0xFF, 0xE6, 0xEA, 0xEF);
            SetBrush(resources, "NvAccentBrush", 0xFF, 0x5A, 0x8F, 0x00);
            SetBrush(resources, "NvAccentTintBrush", 0x16, 0x5A, 0x8F, 0x00);
            SetBrush(resources, "NvNavHoverBrush", 0x0C, 0x00, 0x00, 0x00);
            SetBrush(resources, "NvNavActiveBrush", 0x12, 0x00, 0x00, 0x00);
            SetBrush(resources, "NvTrackBrush", 0xFF, 0xE1, 0xE6, 0xEC);
            SetBrush(resources, "NvChartGridBrush", 0xFF, 0xE2, 0xE7, 0xED);
            SetBrush(resources, "NvStatusOkBrush", 0xFF, 0x05, 0x96, 0x69);
            SetBrush(resources, "NvStatusWarnBrush", 0xFF, 0xD9, 0x77, 0x06);
            SetBrush(resources, "NvStatusInfoBrush", 0xFF, 0x02, 0x84, 0xC7);
            SetBrush(resources, "NvStatusErrorBrush", 0xFF, 0xDC, 0x26, 0x26);
            SetBrush(resources, "NvStatusLabBrush", 0xFF, 0x7C, 0x3A, 0xED);
            SetBrush(resources, "NvTextMutedBrush", 0xFF, 0x57, 0x60, 0x6A);
        }
    }

    private static void SetBrush(ResourceDictionary resources, string key, byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        resources[key] = brush;
    }
}
