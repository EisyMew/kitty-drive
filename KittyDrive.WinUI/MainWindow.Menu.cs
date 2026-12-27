using Microsoft.UI.Xaml;
using Microsoft.Win32;
using static KittyDrive.WinUI.Words;

namespace KittyDrive.WinUI;

public sealed partial class MainWindow
{
    private const string DriveMenuId = "{EE15C2BD-CECB-49F8-A113-CA1BFC528F5B}";
    private const string BlockedMenus = @"Software\Microsoft\Windows\CurrentVersion\Shell Extensions\Blocked";
    private const string MenuOwner = "Kitty Drive - Google Drive context menu workaround";
    private bool readingMenu;

    private static bool HasDriveMenu()
    {
        using var handler = Registry.ClassesRoot.OpenSubKey(@"*\shellex\ContextMenuHandlers\DriveFS 28 or later");
        return string.Equals(handler?.GetValue("") as string, DriveMenuId, StringComparison.OrdinalIgnoreCase);
    }

    private void ReadMenuPreference()
    {
        readingMenu = true;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(BlockedMenus);
            var value = key?.GetValue(DriveMenuId);
            bool owned = value as string == MenuOwner;
            MenuCard.Visibility = Show(owned || value == null && HasDriveMenu());
            MenuToggle.IsOn = owned;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(MenuToggle, T("MenuCompat"));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            MenuCard.Visibility = Visibility.Collapsed;
        }
        finally { readingMenu = false; }
    }

    private void MenuChanged(object sender, RoutedEventArgs e)
    {
        if (readingMenu || test) return;
        try
        {
            if (MenuToggle.IsOn)
            {
                if (!HasDriveMenu()) return;
                using var key = Registry.CurrentUser.CreateSubKey(BlockedMenus);
                if (key.GetValue(DriveMenuId) == null) key.SetValue(DriveMenuId, MenuOwner);
            }
            else
            {
                using var key = Registry.CurrentUser.OpenSubKey(BlockedMenus, writable: true);
                if (key?.GetValue(DriveMenuId) as string == MenuOwner) key.DeleteValue(DriveMenuId, false);
            }
        }
        catch (Exception ex) { Report(ex); }
        finally { ReadMenuPreference(); }
    }
}
