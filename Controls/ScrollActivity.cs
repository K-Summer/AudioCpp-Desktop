using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ScrollBar = System.Windows.Controls.Primitives.ScrollBar;

namespace AudioCppDesktop.Controls;

/// <summary>
/// 跟踪 ScrollViewer 的滚动活动：滚动期间让对应滚动条切换为不透明状态，停止滚动后恢复低透明度。
/// </summary>
public static class ScrollActivity
{
    private static readonly Dictionary<ScrollViewer, DispatcherTimer> Timers = [];
    private static bool _registered;

    /// <summary>滚动条是否处于活动（滚动）状态，供样式触发器绑定。</summary>
    public static readonly DependencyProperty IsActiveProperty =
        DependencyProperty.RegisterAttached(
            "IsActive",
            typeof(bool),
            typeof(ScrollActivity),
            new PropertyMetadata(false));

    public static bool GetIsActive(DependencyObject element) => (bool)element.GetValue(IsActiveProperty);

    public static void SetIsActive(DependencyObject element, bool value) => element.SetValue(IsActiveProperty, value);

    /// <summary>注册全局滚动监听，应用启动时调用一次。</summary>
    public static void Register()
    {
        if (_registered) return;
        _registered = true;
        EventManager.RegisterClassHandler(
            typeof(ScrollViewer),
            ScrollViewer.ScrollChangedEvent,
            new ScrollChangedEventHandler(OnScrollChanged));
    }

    private static void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer viewer) return;
        // 仅响应实际滚动偏移变化；内容尺寸变化本身不触发高亮
        if (Math.Abs(e.VerticalChange) < 0.01 && Math.Abs(e.HorizontalChange) < 0.01) return;
        NotifyScrolling(viewer);
    }

    private static void NotifyScrolling(ScrollViewer viewer)
    {
        foreach (var bar in FindScrollBars(viewer))
        {
            SetIsActive(bar, true);
        }

        if (!Timers.TryGetValue(viewer, out var timer))
        {
            timer = new DispatcherTimer(DispatcherPriority.Background, viewer.Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(700)
            };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                foreach (var bar in FindScrollBars(viewer))
                {
                    SetIsActive(bar, false);
                }
            };
            Timers[viewer] = timer;
            viewer.Unloaded += (_, _) =>
            {
                if (Timers.Remove(viewer, out var existing))
                {
                    existing.Stop();
                }
            };
        }

        timer.Stop();
        timer.Start();
    }

    private static List<ScrollBar> FindScrollBars(DependencyObject root)
    {
        var result = new List<ScrollBar>();
        Collect(root);
        return result;

        void Collect(DependencyObject node)
        {
            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(node, i);
                if (child is ScrollBar bar)
                {
                    result.Add(bar);
                }
                else
                {
                    Collect(child);
                }
            }
        }
    }
}
