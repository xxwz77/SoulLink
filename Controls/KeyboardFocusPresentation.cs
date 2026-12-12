using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace SoulLink.Controls;

/// <summary>Applies one focus visual to WPF controls, including parts from native templates.</summary>
public sealed class KeyboardFocusPresentation : DependencyObject
{
    private static readonly DependencyPropertyKey FromKeyboardPropertyKey =
        DependencyProperty.RegisterReadOnly(nameof(FromKeyboard), typeof(bool), typeof(KeyboardFocusPresentation),
            new PropertyMetadata(false));

    public static readonly DependencyProperty FromKeyboardProperty = FromKeyboardPropertyKey.DependencyProperty;

    public static KeyboardFocusPresentation Current { get; } = new();
    public bool FromKeyboard => (bool)GetValue(FromKeyboardProperty);

    internal static void Install() => _ = Current;

    private KeyboardFocusPresentation()
    {
        InputManager.Current.PreProcessInput += OnInput;

        // Native templates can specify a system focus style directly on a child.
        var prepare = new KeyboardFocusChangedEventHandler(PrepareFocusVisual);
        EventManager.RegisterClassHandler(typeof(FrameworkElement), Keyboard.PreviewGotKeyboardFocusEvent, prepare, handledEventsToo: true);
        EventManager.RegisterClassHandler(typeof(FrameworkContentElement), Keyboard.PreviewGotKeyboardFocusEvent, prepare, handledEventsToo: true);
    }

    private void OnInput(object sender, PreProcessInputEventArgs e)
    {
        var inputEvent = e.StagingItem.Input.RoutedEvent;
        if (inputEvent == Keyboard.PreviewKeyDownEvent && e.StagingItem.Input is KeyEventArgs key)
        {
            // An adorner may remain attached after a pointer click on the focused element.
            // Only navigation should reveal it again, never typing, modifiers or shortcuts.
            var actual = key.Key == Key.System ? key.SystemKey : key.Key;
            bool direction = actual is Key.Left or Key.Right or Key.Up or Key.Down
                or Key.Home or Key.End or Key.PageUp or Key.PageDown;
            if (actual == Key.Tab ||
                (direction && Keyboard.FocusedElement is not (TextBoxBase or PasswordBox)) ||
                (actual == Key.F4 && Keyboard.FocusedElement is ComboBox))
                SetValue(FromKeyboardPropertyKey, true);
        }
        else if (inputEvent == Mouse.PreviewMouseDownEvent || inputEvent == Stylus.PreviewStylusDownEvent ||
            inputEvent == UIElement.PreviewTouchDownEvent)
            SetValue(FromKeyboardPropertyKey, false);
    }

    private static void PrepareFocusVisual(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.NewFocus) || Application.Current is not { } app) return;
        object? key = sender switch
        {
            Window or UserControl or ContextMenu => null,
            ComboBox or MenuItem => SystemParameters.FocusVisualStyleKey,
            TabItem => "TabKeyboardFocusVisual",
            ScrollViewer or ScrollBar or FlowDocumentScrollViewer or Panel or CustomArtworkCanvas or GridSplitter or ItemsControl
                => "CompactKeyboardFocusVisual",
            _ => SystemParameters.FocusVisualStyleKey
        };
        var style = key == null ? null : app.TryFindResource(key) as Style;
        if (sender is FrameworkElement element && element.FocusVisualStyle != style)
            element.SetCurrentValue(FrameworkElement.FocusVisualStyleProperty, style);
        else if (sender is FrameworkContentElement content && content.FocusVisualStyle != style)
            content.SetCurrentValue(FrameworkContentElement.FocusVisualStyleProperty, style);
    }
}
