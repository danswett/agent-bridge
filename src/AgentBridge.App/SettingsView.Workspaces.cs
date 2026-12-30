using AgentBridge.App.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace AgentBridge.App;

public sealed partial class SettingsView
{
    bool choosingWorkspace;

    // Launch's Approve a folder: Project folders shown, and its Add folder started where it can be. Deferred past layout:
    // on the first visit the pane has only just become visible, and a scroll before layout can leave it off-screen.
    internal void AddFolder() => DispatcherQueue.TryEnqueueGuarded(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
    {
        AddWorkspaceButton.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.2 });
        if (AddWorkspaceButton.IsEnabled) { AddWorkspaceButton.Focus(FocusState.Programmatic); OnAddWorkspace(AddWorkspaceButton, new RoutedEventArgs()); }
    });

    async void OnAddWorkspace(object sender, RoutedEventArgs e)
    {
        if (choosingWorkspace || viewModel is not { CanApproveWorkspace: true } v) { return; }
        choosingWorkspace = true;
        try
        {
            var picker = new FolderPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, MainWindow.CurrentHandle);
            picker.FileTypeFilter.Add("*");
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null || !v.ValidateWorkspaceApprovalPath(folder.Path)) { return; }
            var label = new TextBox { Header = "Label", Text = folder.Name, MaxLength = AgentBridge.Protocol.LaunchProtocol.MaxLabel };
            AutomationProperties.SetAutomationId(label, "WorkspaceLabel");
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(new TextBlock { Text = folder.Path, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            content.Children.Add(new TextBlock { Text = SettingsViewModel.WorkspaceApprovalScope, TextWrapping = TextWrapping.Wrap });
            content.Children.Add(label);
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot, RequestedTheme = ActualTheme,
                Title = "Approve project folder?", Content = content,
                PrimaryButtonText = "Approve folder", CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                await v.ApproveWorkspaceAsync(folder.Path, label.Text);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            v.LogTo($"workspace picker or approval dialog failed: {ex.GetType().Name} ({ex.HResult})");
            v.WorkspaceApprovalFailed();
        }
        finally { choosingWorkspace = false; }
    }
}
