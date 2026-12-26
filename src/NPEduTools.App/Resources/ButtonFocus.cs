using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace NPEduTools.Controls;

// Keep real keyboard focus (including accessibility and restoration). Suppress only
// the ring on a directly pressed control, never on a subsequent programmatic focus.
public static class ButtonFocus
{
    public static readonly DependencyProperty PointerProperty =
        DependencyProperty.RegisterAttached("Pointer", typeof(bool), typeof(ButtonFocus), new PropertyMetadata(false));

    public static bool GetPointer(DependencyObject element) => (bool)element.GetValue(PointerProperty);
    public static void SetPointer(DependencyObject element, bool value) => element.SetValue(PointerProperty, value);

    static ButtonFocus()
    {
        foreach (var type in new[] { typeof(Button), typeof(TabItem) })
        {
            EventManager.RegisterClassHandler(type, Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(OnPointer), true);
            EventManager.RegisterClassHandler(type, UIElement.PreviewTouchDownEvent, new EventHandler<TouchEventArgs>(OnPointer), true);
            EventManager.RegisterClassHandler(type, Stylus.PreviewStylusDownEvent, new StylusDownEventHandler(OnPointer), true);
            EventManager.RegisterClassHandler(type, Keyboard.PreviewKeyDownEvent, new KeyEventHandler(Reset), true);
            EventManager.RegisterClassHandler(type, Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(Reset), true);
        }
    }

    private static void OnPointer(object? sender, RoutedEventArgs args)
    {
        if (sender is not UIElement button || GetPointer(button)) return;
        SetPointer(button, true);
        // A cancelled gesture or a non-focusable control may never receive LostKeyboardFocus.
        if (!button.IsKeyboardFocused)
            button.Dispatcher.InvokeAsync(() =>
            {
                if (!button.IsKeyboardFocused) button.ClearValue(PointerProperty);
            }, DispatcherPriority.Background);
    }

    private static void Reset(object sender, RoutedEventArgs args)
    {
        if (args is KeyEventArgs key)
        {
            var pressed = key.Key == Key.System ? key.SystemKey : key.Key;
            if (pressed is Key.LeftShift or Key.RightShift or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt)
                return;
        }
        ((UIElement)sender).ClearValue(PointerProperty);
    }
}
