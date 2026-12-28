using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using AudioCppDesktop.Services;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;

namespace AudioCppDesktop.Controls;

/// <summary>
/// 自动扫描后的音频文件选择对话框：用户可勾选要添加到程序目录 voice-library 的音频文件。
/// </summary>
public sealed class VoiceScanDialog : Window
{
    private readonly List<(CheckBox CheckBox, ScannedAudioFile File)> _items = [];
    private readonly Button _addButton;

    public IReadOnlyList<ScannedAudioFile> SelectedFiles { get; private set; } = [];

    public VoiceScanDialog(IReadOnlyList<ScannedAudioFile> files, string targetDirectory)
    {
        Title = L10n.Get("msg.scan_voice_select_title");
        Width = 720;
        Height = 540;
        MinWidth = 560;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI, Microsoft YaHei UI, Arial");
        FontSize = 12.5;
        Background = TryFindResource("BgMain") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.White;

        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new TextBlock
        {
            Text = L10n.Format("msg.scan_voice_select_prompt", files.Count, targetDirectory),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        };
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        var selectAll = new CheckBox
        {
            Content = L10n.Get("msg.scan_voice_select_all"),
            IsChecked = true,
            Margin = new Thickness(0, 0, 0, 8)
        };
        Grid.SetRow(selectAll, 1);
        root.Children.Add(selectAll);

        var listPanel = new StackPanel();
        foreach (var file in files)
        {
            var checkBox = new CheckBox
            {
                Content = $"{file.DisplayPath}   ({file.SizeText})",
                ToolTip = file.FullPath,
                Tag = file,
                IsChecked = true,
                Margin = new Thickness(0, 0, 0, 7)
            };
            checkBox.Checked += FileSelectionChanged;
            checkBox.Unchecked += FileSelectionChanged;
            _items.Add((checkBox, file));
            listPanel.Children.Add(checkBox);
        }
        selectAll.Checked += (_, _) =>
        {
            foreach (var item in _items) item.CheckBox.IsChecked = true;
        };
        selectAll.Unchecked += (_, _) =>
        {
            foreach (var item in _items) item.CheckBox.IsChecked = false;
        };

        var scrollViewer = new ScrollViewer
        {
            Content = listPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 0, 0, 10)
        };
        Grid.SetRow(scrollViewer, 2);
        root.Children.Add(scrollViewer);

        var footer = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        var buttonsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var cancelButton = new Button
        {
            Content = L10n.Get("msg.cancel"),
            IsCancel = true,
            MinWidth = 84,
            Margin = new Thickness(0, 0, 8, 0),
            Style = TryFindResource("SecondaryButton") as Style
        };
        _addButton = new Button
        {
            Content = L10n.Get("msg.scan_voice_add_button"),
            IsDefault = true,
            MinWidth = 140,
            Style = TryFindResource("PrimaryButton") as Style
        };
        _addButton.Click += (_, _) =>
        {
            SelectedFiles = _items.Where(i => i.CheckBox.IsChecked == true).Select(i => i.File).ToList();
            DialogResult = true;
        };
        buttonsPanel.Children.Add(cancelButton);
        buttonsPanel.Children.Add(_addButton);
        DockPanel.SetDock(buttonsPanel, Dock.Right);
        footer.Children.Add(buttonsPanel);
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        Content = root;
        UpdateAddButtonState();
    }

    private void FileSelectionChanged(object sender, RoutedEventArgs e)
    {
        UpdateAddButtonState();
    }

    private void UpdateAddButtonState()
    {
        var count = _items.Count(i => i.CheckBox.IsChecked == true);
        _addButton.Content = $"{L10n.Get("msg.scan_voice_add_button")} ({count})";
        _addButton.IsEnabled = count > 0;
    }
}
