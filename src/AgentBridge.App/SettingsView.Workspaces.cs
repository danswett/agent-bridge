using AgentBridge.App.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace AgentBridge.App;

public sealed partial class SettingsView
{
    bool choosingWorkspace;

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
