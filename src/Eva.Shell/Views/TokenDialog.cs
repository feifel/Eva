using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Eva.Shell.ViewModels;

namespace Eva.Shell.Views;

/// <summary>
/// TEMPORARY M365 test mode dialog. Its own top-level window so it also appears while the
/// widget is hidden in the tray. The input is masked; Enter saves, Esc cancels.
/// </summary>
public sealed class TokenDialog : Window
{
    private bool _closingByViewModel;

    public TokenDialog(TokenPromptViewModel viewModel)
    {
        DataContext = viewModel;
        Title = Strings.Get("m365token.title");
        Width = 500;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var input = new TextBox { IsUndoEnabled = false, PasswordChar = '●', Watermark = Strings.Get("m365token.watermark") };
        input.Bind(TextBox.TextProperty, new Binding(nameof(viewModel.Token)) { Mode = BindingMode.TwoWay });

        var reason = Text(nameof(viewModel.Reason));
        var message = Text(nameof(viewModel.Message));
        message.FontWeight = FontWeight.SemiBold;

        var buttons = new WrapPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(Button("m365token.explorer", viewModel.OpenExplorerCommand));
        buttons.Children.Add(Button("m365token.save", viewModel.SaveCommand, isDefault: true));
        buttons.Children.Add(Button("m365token.cancel", viewModel.CancelCommand, isCancel: true));

        Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = Strings.Get("m365token.temporary"), FontWeight = FontWeight.Bold,
                    TextWrapping = TextWrapping.Wrap },
                reason,
                input,
                message,
                buttons,
            },
        };

        Opened += (_, _) => input.Focus();
        Closing += (_, e) =>
        {
            if (_closingByViewModel)
                return;
            e.Cancel = true; // the view model decides; it closes the window on success
            viewModel.CancelCommand.Execute(null);
        };
    }

    public void CloseFromViewModel()
    {
        _closingByViewModel = true;
        Close();
    }

    private static TextBlock Text(string property)
    {
        var block = new TextBlock { TextWrapping = TextWrapping.Wrap };
        block.Bind(TextBlock.TextProperty, new Binding(property));
        return block;
    }

    private static Button Button(
        string key, System.Windows.Input.ICommand command, bool isDefault = false, bool isCancel = false) => new()
    {
        Content = Strings.Get(key),
        Command = command,
        IsDefault = isDefault,
        IsCancel = isCancel,
        Margin = new Thickness(8, 0, 0, 0),
    };
}
