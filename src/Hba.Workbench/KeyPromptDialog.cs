using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Hba.Core;

namespace Hba.Workbench;

// Asks for the keyfile of an encrypted archive that would not open. "Choose keyfile..." runs the
// file picker here and checks the size, so a wrong-sized file is reported in the dialog and the
// user can pick again; a valid 32-byte key closes the dialog with its bytes. Cancel closes with null.
public sealed class KeyPromptDialog : Window
{
    private readonly TextBlock _error;

    private KeyPromptDialog(string title, string message)
    {
        Title = title;
        Width = 440;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = new DynamicResourceExtension("HbaEditorBrush");

        var choose = new Button { Content = "Choose keyfile...", IsDefault = true, MinWidth = 120 };
        choose.Classes.Add("dialog");
        choose.Click += async (_, _) => await ChooseAsync();

        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 96, Margin = new Thickness(8, 0, 0, 0) };
        cancel.Classes.Add("dialog");
        cancel.Click += (_, _) => Close((PickedKey?)null);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
            Children = { choose, cancel },
        };

        var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap };
        text[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("HbaTextBrush");

        _error = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false,
            Margin = new Thickness(0, 8, 0, 0),
            Foreground = new SolidColorBrush(Color.Parse("#F14C4C")),
        };

        Content = new StackPanel { Margin = new Thickness(18), Children = { text, _error, buttons } };
    }

    private async Task ChooseAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open 32-byte keyfile",
            AllowMultiple = false,
        });
        if (files.Count == 0)
        {
            return;
        }
        try
        {
            string keyPath = files[0].Path.LocalPath;
            long length = new System.IO.FileInfo(keyPath).Length;
            if (length != Format.AeadKeySize)
            {
                // Checked before reading, so a huge file picked by mistake is never loaded.
                ShowError($"That file is {length} bytes; a keyfile must be {Format.AeadKeySize} bytes. Choose another.");
                return;
            }
            Close(new PickedKey(await System.IO.File.ReadAllBytesAsync(keyPath), keyPath));
        }
        catch (System.Exception ex)
        {
            ShowError($"Could not read that file: {ex.Message}");
        }
    }

    private void ShowError(string message)
    {
        _error.Text = message;
        _error.IsVisible = true;
    }

    // The key the user chose, or null if they cancelled.
    public static Task<PickedKey?> Ask(Window owner, string title, string message) =>
        new KeyPromptDialog(title, message).ShowDialog<PickedKey?>(owner);
}

// A keyfile the user picked: its 32 bytes and the path they came from.
public sealed record PickedKey(byte[] Bytes, string Path);
