using KittyDrive.Sync.Host;
using KittyDrive.Sync.Safety;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using static KittyDrive.WinUI.Words;

namespace KittyDrive.WinUI;

public sealed partial class MainWindow
{
    private async void AuditClick(object sender, RoutedEventArgs e)
    {
        if (operation != null || !await ConfirmAsync(T("AuditTitle"), T("AuditInfo"), T("AuditFiles"))) return;
        SafetyReport? result = null;
        await RunAsync("AuditRunning", async ct => result = await Task.Run(() => model.InspectFilesAsync(ct), ct), true);
        if (result is not { } r || closing) return;
        await ShowAuditAsync(r);
    }

    private Task<bool> ShowAuditAsync(SafetyReport r) =>
        ConfirmAsync(T("AuditTitle"), T("AuditResult", r.Roots, r.Checked, r.Match, r.Different,
            r.MissingLocal, r.MissingRemote, r.Online, r.Unknown, r.Untracked, r.UnreadableFolders), items: r.Examples.Count == 0 ? null :
            r.Examples.Select(item => T(item.Reason) + " · " + item.Path));

    private async void ProtectClick(object sender, RoutedEventArgs e)
    {
        if (operation != null || !await ConfirmAsync(T("SaveUnsent"), T("QueueInfo"), T("SaveUnsent"))) return;
        int? count = null;
        await RunAsync("Working", async ct => count = await Task.Run(() => model.ProtectQueued(ct), ct), true);
        if (count != null) await ConfirmAsync(T("SaveUnsent"), T("QueueResult", count.Value));
    }

    private async void VersionsClick(object sender, RoutedEventArgs e)
    {
        if (closing || operation != null || dialogOpen) return;
        try
        {
            var store = model.Recovery;
            var selected = await PickVersionAsync(store);
            if (selected == null || closing) return;
            string? saved = null;
            await RunAsync("Working", async ct =>
            {
                var picker = new FolderPicker();
                WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
                picker.FileTypeFilter.Add("*");
                if (await picker.PickSingleFolderAsync() is { } folder)
                {
                    string path = folder.Path;
                    saved = await Task.Run(() => store.Restore(selected, path, ct), ct);
                }
            }, true);
            if (saved != null) await ConfirmAsync(T("RestoredFile"), saved);
        }
        catch (Exception ex) { Report(ex); }
    }

    private async Task<SavedCopy?> PickVersionAsync(RecoveryStore store)
    {
        dialogOpen = true;
        try
        {
            var stack = new StackPanel { Spacing = 8 };
            var kinds = new ComboBox { ItemsSource = new[] { T("CopiesAll"), T("CopyDeleted"), T("CopyReplaced"),
                T("CopyUnsent"), T("CopyRevision") }, SelectedIndex = 0 };
            var filter = new TextBox { PlaceholderText = T("VersionFilter") };
            var find = new Button { Content = T("VersionFind") };
            var bar = new Grid { ColumnSpacing = 8 };
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bar.ColumnDefinitions.Add(new ColumnDefinition());
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(filter, 1);
            Grid.SetColumn(find, 2);
            bar.Children.Add(kinds);
            bar.Children.Add(filter);
            bar.Children.Add(find);
            stack.Children.Add(bar);
            var list = new ListView { Height = Math.Clamp(Shell.ActualHeight - 435, 100, 315), MaxWidth = 475 };
            var previous = new Button { Content = T("CopiesPrev") };
            var next = new Button { Content = T("CopiesNext") };
            var pages = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            pages.Children.Add(previous);
            pages.Children.Add(next);
            var status = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
            pages.Children.Add(status);
            stack.Children.Add(list);
            stack.Children.Add(pages);
            stack.Children.Add(new TextBlock { Text = T("RestoreInfo"), TextWrapping = TextWrapping.Wrap });
            var dialog = new ContentDialog { XamlRoot = Shell.XamlRoot, RequestedTheme = Shell.ActualTheme,
                Title = T("RecoveryBrowse"), Content = stack, PrimaryButtonText = T("RestoreCopy"),
                IsPrimaryButtonEnabled = false, CloseButtonText = T("Close"), DefaultButton = ContentDialogButton.Close };
            var cursors = new Stack<long>();
            List<SavedCopy> data = [];
            string query = "";
            async Task LoadAsync(bool reset)
            {
                kinds.IsEnabled = find.IsEnabled = filter.IsEnabled = previous.IsEnabled = next.IsEnabled = false;
                list.Items.Clear();
                data.Clear();
                dialog.IsPrimaryButtonEnabled = false;
                status.Text = T("Working");
                if (reset) { cursors.Clear(); query = filter.Text.Trim(); }
                CopyKind? kind = kinds.SelectedIndex > 0 ? (CopyKind)(kinds.SelectedIndex - 1) : null;
                long before = cursors.Count > 0 ? cursors.Peek() : long.MaxValue;
                try
                {
                    data = await Task.Run(() => store.List(before, kind, query));
                    foreach (var c in data.Take(50))
                        list.Items.Add(new TextBlock { Text = $"{T("Copy" + c.Kind)}  ·  {c.Utc.ToLocalTime():g}  ·  {Bytes(c.Size)}\n{c.Original}",
                            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 5) });
                    status.Text = data.Count == 0 ? T("CopiesEmpty") : T("CopiesPage", cursors.Count + 1);
                    next.IsEnabled = data.Count > 50;
                }
                catch { status.Text = T("FailedAction"); }
                finally { previous.IsEnabled = cursors.Count > 0; kinds.IsEnabled = find.IsEnabled = filter.IsEnabled = true; }
            }
            await LoadAsync(true);
            list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedIndex >= 0;
            next.Click += async (_, _) => { cursors.Push(data[49].Id); await LoadAsync(false); };
            previous.Click += async (_, _) => { cursors.Pop(); await LoadAsync(false); };
            kinds.SelectionChanged += async (_, _) => await LoadAsync(true);
            find.Click += async (_, _) => await LoadAsync(true);
            motion.OnDialogLoad(stack);
            return await dialog.ShowAsync() == ContentDialogResult.Primary && list.SelectedIndex >= 0
                ? data[list.SelectedIndex] : null;
        }
        finally { dialogOpen = false; }
    }
}
