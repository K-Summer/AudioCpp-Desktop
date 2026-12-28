using System.Windows;
using System.Windows.Controls;
using Button = System.Windows.Controls.Button;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using TextBox = System.Windows.Controls.TextBox;

namespace AudioCppDesktop.Controls;

/// <summary>简单的单行文本输入对话框，用于重命名音色等操作。</summary>
public sealed class TextInputDialog : Window
{
    private readonly TextBox _input;

    public string InputText => _input.Text.Trim();

    public TextInputDialog(Window? owner, string title, string prompt, string initialText)
    {
        Owner = owner;
        Title = title;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI, Microsoft YaHei UI, Arial");
        FontSize = 12.5;
        Background = TryFindResource("BgMain") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.White;

        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var promptBlock = new TextBlock
        {
            Text = prompt,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        };
        Grid.SetRow(promptBlock, 0);
        root.Children.Add(promptBlock);

        _input = new TextBox
        {
            Text = initialText,
            Style = TryFindResource("InputTextBox") as Style
        };
        _input.Loaded += (_, _) =>
        {
            _input.Focus();
            _input.SelectAll();
        };
        Grid.SetRow(_input, 1);
        root.Children.Add(_input);

        var buttonsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0)
        };
        var cancelButton = new Button
        {
            Content = AudioCppDesktop.Services.L10n.Get("msg.cancel"),
            IsCancel = true,
            MinWidth = 80,
            Margin = new Thickness(0, 0, 8, 0),
            Style = TryFindResource("SecondaryButton") as Style
        };
        var okButton = new Button
        {
            Content = AudioCppDesktop.Services.L10n.Get("msg.ok"),
            IsDefault = true,
            MinWidth = 80,
            Style = TryFindResource("PrimaryButton") as Style
        };
        okButton.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_input.Text))
            {
                return;
            }
            DialogResult = true;
        };
        buttonsPanel.Children.Add(cancelButton);
        buttonsPanel.Children.Add(okButton);
        Grid.SetRow(buttonsPanel, 2);
        root.Children.Add(buttonsPanel);

        Content = root;
    }
}
