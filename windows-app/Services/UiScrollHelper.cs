using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LiveCamHost.ViewModels;

namespace LiveCamHost.Services;

public static class UiScrollHelper
{
    public static void IsolateBringIntoView(FrameworkElement element)
    {
        element.RequestBringIntoView += (_, args) => args.Handled = true;
    }

    public static void AttachAutoScroll(INotifyCollectionChanged items, ListBox listBox, Func<bool> shouldAutoScroll, System.Windows.Threading.Dispatcher dispatcher)
    {
        IsolateBringIntoView(listBox);

        items.CollectionChanged += (_, _) =>
        {
            if (!shouldAutoScroll())
            {
                return;
            }

            _ = dispatcher.BeginInvoke(() =>
            {
                ScrollViewer? inner = FindDescendant<ScrollViewer>(listBox);
                if (inner is not null)
                {
                    inner.ScrollToEnd();
                }
            });
        };
    }

    public static void BubbleMouseWheelToParent(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || sender is not DependencyObject control)
        {
            return;
        }

        ScrollViewer? inner = FindDescendant<ScrollViewer>(control);
        bool atBoundary = inner is null
            || inner.ScrollableHeight <= 0.5
            || (e.Delta > 0 && inner.VerticalOffset <= 0.5)
            || (e.Delta < 0 && inner.VerticalOffset >= inner.ScrollableHeight - 0.5);

        if (!atBoundary)
        {
            return;
        }

        DependencyObject? parent = VisualTreeHelper.GetParent(control);
        while (parent is not null && parent is not UIElement)
        {
            parent = VisualTreeHelper.GetParent(parent);
        }

        if (parent is UIElement parentElement)
        {
            e.Handled = true;
            var forwarded = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = UIElement.MouseWheelEvent,
                Source = sender
            };
            parentElement.RaiseEvent(forwarded);
        }
    }

    public static async Task HandleSerialInputKeyDownAsync(MainViewModel viewModel, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        e.Handled = true;
        await viewModel.ExecuteSerialCommandAsync();
    }

    public static async Task SendQuickCommandFromSenderAsync(MainViewModel viewModel, object sender)
    {
        if (sender is FrameworkElement { Tag: string cmd } && !string.IsNullOrWhiteSpace(cmd))
        {
            await viewModel.ExecuteSerialCommandAsync(cmd);
        }
    }

    public static bool CopySerialLogToClipboard(MainViewModel viewModel)
    {
        string text = viewModel.BuildSerialMonitorClipboardText();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        try
        {
            Clipboard.SetText(text);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                return match;
            }

            T? nested = FindDescendant<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }
}
