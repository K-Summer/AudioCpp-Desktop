using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace AudioCppDesktop.Controls;

/// <summary>
/// 自适应高度的日志显示控件：根据当前文本内容与可用宽度测量所需高度，
/// 在最小/最大高度范围内平滑扩展或收缩；内容超出最大高度时才显示纵向滚动条。
/// </summary>
public sealed class AdaptiveLogView : System.Windows.Controls.TextBox
{
    private bool _updateScheduled;
    private bool _updatingHeight;

    public double MinAutoHeight { get; set; } = 72;
    public double MaxAutoHeight { get; set; } = 260;
    public int SmoothDurationMs { get; set; } = 160;

    public AdaptiveLogView()
    {
        IsReadOnly = true;
        TextWrapping = TextWrapping.Wrap;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden;
        VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        Loaded += (_, _) => UpdateHeight(immediate: true);
    }

    protected override void OnTextChanged(TextChangedEventArgs e)
    {
        base.OnTextChanged(e);
        ScheduleUpdate();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (Math.Abs(sizeInfo.NewSize.Width - sizeInfo.PreviousSize.Width) > 0.5)
        {
            ScheduleUpdate();
        }
    }

    private void ScheduleUpdate()
    {
        if (_updateScheduled) return;
        _updateScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _updateScheduled = false;
            UpdateHeight(immediate: false);
        }));
    }

    private void UpdateHeight(bool immediate)
    {
        if (_updatingHeight || ActualWidth <= 0) return;
        _updatingHeight = true;
        try
        {
            var contentHeight = MeasureContentHeight(ActualWidth);
            var maxHeight = Math.Max(MinAutoHeight, MaxAutoHeight);
            var needsScroll = contentHeight > maxHeight + 0.5;
            var targetHeight = needsScroll ? maxHeight : Math.Max(MinAutoHeight, Math.Ceiling(contentHeight));
            var desiredVisibility = needsScroll ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden;
            if (VerticalScrollBarVisibility != desiredVisibility)
            {
                VerticalScrollBarVisibility = desiredVisibility;
            }

            if (immediate || SmoothDurationMs <= 0)
            {
                BeginAnimation(HeightProperty, null);
                Height = targetHeight;
                return;
            }

            var currentHeight = ActualHeight > 0 ? ActualHeight : targetHeight;
            if (Math.Abs(currentHeight - targetHeight) <= 0.5)
            {
                return;
            }

            var animation = new DoubleAnimation(currentHeight, targetHeight, TimeSpan.FromMilliseconds(SmoothDurationMs))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.HoldEnd
            };
            BeginAnimation(HeightProperty, animation);
        }
        finally
        {
            _updatingHeight = false;
        }
    }

    private double MeasureContentHeight(double availableWidth)
    {
        var text = Text ?? string.Empty;
        if (text.Length == 0)
        {
            return MinAutoHeight;
        }

        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var maxTextWidth = Math.Max(20,
            availableWidth - Padding.Left - Padding.Right - BorderThickness.Left - BorderThickness.Right - 8);
        var foreground = Foreground ?? System.Windows.Media.Brushes.White;

        var formatted = new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection,
            typeface,
            FontSize,
            foreground,
            pixelsPerDip)
        {
            MaxTextWidth = maxTextWidth,
            TextAlignment = TextAlignment.Left,
            Trimming = TextTrimming.None
        };

        var contentHeight = formatted.Height;
        if (text.EndsWith('\n'))
        {
            // FormattedText 对末尾换行可能不额外计入行高，这里补一整行，避免最后一行被截断
            var lineHeightProbe = new FormattedText(
                "Ag",
                CultureInfo.CurrentUICulture,
                FlowDirection,
                typeface,
                FontSize,
                foreground,
                pixelsPerDip);
            contentHeight += lineHeightProbe.Height;
        }

        return contentHeight + Padding.Top + Padding.Bottom + BorderThickness.Top + BorderThickness.Bottom + 8;
    }
}
