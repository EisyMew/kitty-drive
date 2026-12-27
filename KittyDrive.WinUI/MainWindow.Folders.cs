using KittyDrive.Sync.Host;
using KittyDrive.Sync.Safety;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using static KittyDrive.WinUI.Words;

namespace KittyDrive.WinUI;

public sealed partial class MainWindow
{
    private readonly List<(PlaygroundFolder Folder, TextBlock Title)> folderRows = [];
    private string? folderLanguage;

    private void RenderFolders(List<string> titles)
    {
        if (folderLanguage != Culture.Name || !folderRows.Select(row => row.Folder).SequenceEqual(model.Companions))
        {
            UpdateCounts();
            DriveCards.Children.Clear();
            FolderCards.Children.Clear();
            folderRows.Clear();
            folderLanguage = Culture.Name;
            foreach (var folder in model.Companions)
            {
                var stack = new StackPanel { Spacing = 10 };
                var title = new TextBlock { Style = LinkedTitle.Style, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
                stack.Children.Add(title);
                stack.Children.Add(new TextBlock { Style = LinkedNote.Style, Text = T(folder.InSidebar ? "DriveLab" : "FolderLab") });
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9 };
                void Add(string label, RoutedEventHandler action)
                {
                    var button = new Button { Style = (Style)Application.Current.Resources[label is "OpenFolder" or "OpenDrive" ? "Primary" : "Touch"], Content = T(label) };
                    button.Click += action;
                    buttons.Children.Add(button);
                }
                Add(folder.InSidebar ? "OpenDrive" : "OpenFolder", (_, _) => Open(folder.Root));
                Add("OpenLab", (_, _) => Open(folder.Cloud));
                Add("Detach", async (_, _) =>
                {
                    if (operation != null || !await ConfirmAsync(T(folder.InSidebar ? "DetachDriveTitle" : "DetachTitle"), folder.Root + "\n" + T("KeepCompanion"), T("Detach"))) return;
                    await RunAsync("Working", _ => Task.Run(() => model.DetachCompanionAsync(folder)));
                });
                stack.Children.Add(buttons);
                var card = new Border { Style = (Style)Application.Current.Resources["Card"], Child = stack };
                (folder.InSidebar ? DriveCards : FolderCards).Children.Add(card);
                folderRows.Add((folder, title));
                if (loaded) motion.Enter(card);
            }
        }
        for (var i = 0; i < titles.Count; i++)
            if (folderRows[i].Title.Text != titles[i]) folderRows[i].Title.Text = titles[i];
    }

    private async void AddFolderClick(object sender, RoutedEventArgs e)
    {
        if (operation != null || dialogOpen || model.Session == null) return;
        bool dedicated = ReferenceEquals(sender, AddDriveButton);
        var kind = dedicated ? ConnectionKind.DedicatedDrive : ConnectionKind.OriginalFolder;
        while (!closing)
        {
            FolderReview? review = null;
            string? conflict = null;
            await RunAsync("Checking", async ct =>
            {
                var picker = new FolderPicker { CommitButtonText = T(dedicated ? "UseForDrive" : "UseForFolder") };
                WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
                picker.FileTypeFilter.Add("*");
                var selected = await picker.PickSingleFolderAsync();
                if (selected == null || ct.IsCancellationRequested) return;
                try { review = await Task.Run(() => model.PreviewFolderAsync(selected.Path, ct, kind), ct); }
                catch (FolderOverlapException ex) { conflict = T(ex.Code, ex.Existing); }
                catch (KittyDrive.Sync.DriveException ex) when (ex.Code is "BadRoot" or "ForeignRoot" or "ProviderMarker" or "RootCheckFailed" or "NeedNtfs" or "EmptyDriveRequired")
                { conflict = T(ex.Code); }
            }, cancelable: true);
            if (closing) return;
            if (conflict != null)
            {
                if (await ConfirmAsync(T(dedicated ? "DriveConflict" : "FolderConflict"), conflict, T("ChooseAnother"))) continue;
                return;
            }
            if (review == null) return;
            using var plan = review.Plan;
            if (!plan.CanAttach)
            {
                if (await ConfirmAsync(T(dedicated ? "DriveConflict" : "FolderConflict"), T("BlockedFolder"), T("ChooseAnother"),
                    plan.Items.Where(i => i.Kind is IntakeKind.Blocked or IntakeKind.Conflict).Select(i => i.Relative).Take(12))) continue;
                return;
            }
            var message = dedicated ? T("ConfirmDrive", plan.Root, Path.GetFileName(plan.Root))
                : T("ConfirmFolder", plan.Root, plan.Count(IntakeKind.Upload), Bytes(plan.UploadBytes), plan.Count(IntakeKind.Skip));
            if (!await ConfirmAsync(T(dedicated ? "AddDrive" : "AddFolder"), message,
                T(dedicated ? "StartIndependent" : "StartFolder"))) return;
            await RunAsync("Starting", ct => Task.Run(() => model.AddFolderAsync(review, ct)));
            if (model.Companions.Contains(review.Folder)) Fold(dedicated ? DrivesToggle : FoldersToggle, true);
            return;
        }
    }
}
