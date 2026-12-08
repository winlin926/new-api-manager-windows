using System.Runtime.InteropServices;

namespace NewApiManager.Infrastructure;

internal static class WindowsShellInterop
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwcpRound = 2;

    // COLORREF is 0x00BBGGRR
    private const uint LightBorderColorRef = 0x00DCD7D7;
    private const uint DarkBorderColorRef = 0x003E3A3A;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int attributeValue, int attributeSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref uint attributeValue, int attributeSize);

    [DllImport("user32.dll")]
    internal static extern bool SetForegroundWindow(IntPtr hWnd);

    public static void ApplyWindowAttributes(IntPtr hwnd, bool isDark)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var darkModeValue = isDark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref darkModeValue, sizeof(int));

            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                var cornerPreference = DwmwcpRound;
                _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref cornerPreference, sizeof(int));

                var borderColor = isDark ? DarkBorderColorRef : LightBorderColorRef;
                _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderColor, sizeof(uint));
            }
        }
        catch
        {
            // Non-critical DWM hints should never block rendering on older Windows builds.
        }
    }
}
