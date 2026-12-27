using KittyDrive.Sync;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static KittyDrive.WinUI.Words;

namespace KittyDrive.WinUI;

public sealed partial class MainWindow
{
    private async void FirstNotice()
    {
        if (closing || model.NoticeAccepted) return;
        try
        {
            if (!await NoticeAsync(true) || closing)
            {
                await QuitAsync();
                return;
            }
            model.AcceptNotice();
            Navigation.IsEnabled = true;
            StartSession();
        }
        catch (Exception ex)
        {
            Report(ex);
            await QuitAsync();
        }
    }

    private async void NoticeClick(object sender, RoutedEventArgs e) => await NoticeAsync(false);

    private async Task<bool> NoticeAsync(bool first)
    {
        if (closing || dialogOpen) return false;
        dialogOpen = true;
        try
        {
            var content = new StackPanel { Spacing = 10 };
            foreach (var key in new[] { "RiskTitle", "RiskDetails", "Safeguards", "LiabilityTitle", "Liability" })
                content.Children.Add(new TextBlock
                {
                    Text = T(key), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
                    FontWeight = key.EndsWith("Title") ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal
                });
            var dialog = new ContentDialog
            {
                XamlRoot = Shell.XamlRoot, RequestedTheme = Shell.ActualTheme, Title = T("NoticeTitle"),
                Content = new ScrollViewer { Content = content, MaxHeight = Math.Clamp(Shell.ActualHeight - 240, 150, 420) },
                PrimaryButtonText = first ? T("AcceptNotice") : "",
                CloseButtonText = T(first ? "Quit" : "Close"), DefaultButton = ContentDialogButton.None
            };
            motion.OnDialogLoad(content);
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally { dialogOpen = false; }
    }

    private async void ManualClientClick(object sender, RoutedEventArgs e)
    {
        if (operation != null || dialogOpen || closing || model.Google.Account != null || model.Profile != null) return;
        dialogOpen = true;
        var id = new TextBox { Header = "Client ID", MaxLength = 512, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };
        var secret = new PasswordBox { Header = "Client Secret", MaxLength = 2048, PasswordRevealMode = PasswordRevealMode.Hidden };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        try
        {
            var fields = new StackPanel { Spacing = 12 };
            fields.Children.Add(new TextBlock { Text = T("ClientPurpose"), TextWrapping = TextWrapping.Wrap });
            fields.Children.Add(new TextBlock { Text = T("ClientHelp"), TextWrapping = TextWrapping.Wrap });
            fields.Children.Add(id);
            fields.Children.Add(secret);
            fields.Children.Add(error);
            var dialog = new ContentDialog
            {
                XamlRoot = Shell.XamlRoot, RequestedTheme = Shell.ActualTheme,
                Title = T("ManualClient"), PrimaryButtonText = T("SaveClient"), CloseButtonText = T("Cancel"),
                Content = fields, IsPrimaryButtonEnabled = false
            };
            void Validate() => dialog.IsPrimaryButtonEnabled =
                !string.IsNullOrWhiteSpace(id.Text) && !string.IsNullOrWhiteSpace(secret.Password);
            id.TextChanged += (_, _) => Validate();
            secret.PasswordChanged += (_, _) => Validate();
            dialog.PrimaryButtonClick += (_, args) =>
            {
                try { model.Google.ImportDesktop(id.Text, secret.Password); }
                catch (Exception ex)
                {
                    args.Cancel = true;
                    error.Text = T(ex is DriveException d ? d.Code : "Error");
                    error.Visibility = Visibility.Visible;
                }
            };
            motion.OnDialogLoad(fields);
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                ClientGuide.IsExpanded = false;
                InvalidatePreview();
            }
        }
        catch (Exception ex) { Report(ex); }
        finally { secret.Password = ""; id.Text = ""; dialogOpen = false; }
    }
}
