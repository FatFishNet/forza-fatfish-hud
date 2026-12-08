using System.Windows.Input;
using NHotkey;
using NHotkey.Wpf;

namespace ForzaOverlay.App.Services;

public static class GlobalHotkeyService
{
    private const string ToggleHudHotkeyName = "ForzaOverlay.ToggleHud";

    public static event Action? ToggleHudRequested;

    public static bool TryApply(string hotkeyText)
    {
        if (!HotkeyGesture.TryParse(hotkeyText, out Key key, out ModifierKeys modifiers))
        {
            return false;
        }

        try
        {
            HotkeyManager.Current.AddOrReplace(ToggleHudHotkeyName, key, modifiers, OnToggleHud);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException
            or HotkeyAlreadyRegisteredException
            or System.Runtime.InteropServices.ExternalException)
        {
            // HotkeyAlreadyRegisteredException 直接继承 Exception（既不是 COMException
            // 也不是 InvalidOperationException），热键被别的程序占用时只认这一条。
            // 漏掉它 = 抢不到热键就冒泡到 OnStartup，程序启动即退。
            return false;
        }
    }

    public static void Clear()
    {
        try
        {
            HotkeyManager.Current.Remove(ToggleHudHotkeyName);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException
            or HotkeyAlreadyRegisteredException
            or System.Runtime.InteropServices.ExternalException)
        {
        }
    }

    private static void OnToggleHud(object? sender, HotkeyEventArgs e)
    {
        e.Handled = true;
        ToggleHudRequested?.Invoke();
    }
}
