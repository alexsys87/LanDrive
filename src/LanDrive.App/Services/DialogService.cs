using LanDrive.App.Localization;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace LanDrive.App.Services;

/// <summary>Confirmation dialogs as Fluent ContentDialog shown in MainWindow's ContentDialogHost.</summary>
public sealed class DialogService
{
    private readonly IContentDialogService _contentDialogs;

    public DialogService(IContentDialogService contentDialogs) => _contentDialogs = contentDialogs;

    public async Task<bool> ConfirmAsync(string title, string message, string primaryText, bool destructive = false, string? closeText = null)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new System.Windows.Controls.TextBlock { Text = message, TextWrapping = System.Windows.TextWrapping.Wrap, MaxWidth = 460 },
            PrimaryButtonText = primaryText,
            CloseButtonText = closeText ?? Loc.Get("Cancel"),
            DefaultButton = ContentDialogButton.Close,
            PrimaryButtonAppearance = destructive ? ControlAppearance.Danger : ControlAppearance.Primary,
        };

        var result = await _contentDialogs.ShowAsync(dialog, CancellationToken.None);
        return result == ContentDialogResult.Primary;
    }

    /// <summary>Asks for a line of text (new folder name, rename); null if cancelled.</summary>
    public async Task<string?> PromptAsync(string title, string initial, string primaryText)
    {
        var box = new Wpf.Ui.Controls.TextBox { Text = initial, MinWidth = 360 };
        box.Loaded += (_, _) =>
        {
            box.Focus();
            int dot = initial.LastIndexOf('.');
            box.Select(0, dot > 0 ? dot : initial.Length);
        };
        var dialog = new ContentDialog
        {
            Title = title,
            Content = box,
            PrimaryButtonText = primaryText,
            CloseButtonText = Loc.Get("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };
        var result = await _contentDialogs.ShowAsync(dialog, CancellationToken.None);
        return result == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(box.Text) ? box.Text.Trim() : null;
    }

    /// <summary>Shows a message with a single close button.</summary>
    public async Task AlertAsync(string title, string message)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new System.Windows.Controls.TextBlock { Text = message, TextWrapping = System.Windows.TextWrapping.Wrap, MaxWidth = 460 },
            CloseButtonText = Loc.Get("Close"),
        };
        await _contentDialogs.ShowAsync(dialog, CancellationToken.None);
    }
}
