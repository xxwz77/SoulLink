using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using SoulLink.Controls;
using SoulLink.Views;

internal static class FocusVisualCheck
{
    private const uint KeyDown = 0x0100;
    private const uint KeyUp = 0x0101;

    internal static int Run()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/SoulLink;component/Theme/Styles.xaml")
        });
        _ = KeyboardFocusPresentation.Current;
        var repository = new PluginRepositoryPage();
        var window = new Window
        {
            Content = repository,
            Width = 820, Height = 580, Left = -10000, Top = -10000,
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual
        };
        try
        {
            window.Show();
            Pump();
            VerifyRepo(window, repository);
            VerifyControls(app, window);
            VerifyDialog(window);
        }
        finally
        {
            window.Close();
            app.Shutdown();
        }
        Console.WriteLine("PASS: WPF module repository, tab and arrow navigation, same-control mouse click, scrolling, inputs, native templates, popup and dialog keyboard cues.");
        return 0;
    }

    private static void VerifyRepo(Window window, PluginRepositoryPage repository)
    {
        var autoUpdate = Find<CheckBox>(repository, "AutoUpdateButton");
        var firstTab = Find<Button>(repository, "SoulLinkTab");
        var secondTab = Find<Button>(repository, "ClientTab");
        var cards = Find<ScrollViewer>(repository, "RepositoryCards");
        Require(!cards.Focusable && !cards.IsTabStop, "Module cards cannot take focus away from their buttons.");
        Require(autoUpdate.Focus(), "The module repository takes keyboard focus.");
        SendKey(window, 0x09);
        Require(firstTab.IsKeyboardFocused, "Tab reaches the first module category.");
        var ring = RequireCue(firstTab);
        Require(ring.BorderThickness == new Thickness(2) && !ring.IsHitTestVisible, "The category focus cue is a solid 2 DIP border.");
        SendKey(window, 0x09);
        Require(secondTab.IsKeyboardFocused, "Tab reaches the second module category.");
        RequireCue(secondTab);
        SendShiftTab(window);
        Require(firstTab.IsKeyboardFocused, "Shift+Tab returns to the preceding category.");
        RequireCue(firstTab);
        SendKey(window, 0x09);
        Click(secondTab);
        Require(secondTab.IsKeyboardFocused, "Click retains the category's keyboard focus for subsequent navigation.");
        Require(VisibleCue(secondTab) == null, "Click hides the cue even when the same button keeps focus.");
        SendKey(window, 0x11); // Ctrl alone must not revive a mouse-hidden adorner.
        Require(!KeyboardFocusPresentation.Current.FromKeyboard && VisibleCue(secondTab) == null,
            "Modifier keys cannot bring back a dismissed focus border.");
        VerifyClientCards(window, repository, secondTab, cards);
        Click(cards);
        Require(VisibleCue(cards) == null && !cards.IsKeyboardFocused, "Clicking empty repository space never outlines the scroller.");
    }

    private static void VerifyClientCards(Window window, PluginRepositoryPage repository, Button tab, ScrollViewer cards)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        typeof(PluginRepositoryPage).GetMethod("OnPageActivated", flags)!.Invoke(repository, null);
        try
        {
            tab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
            var clientButtons = Visuals(cards).OfType<Button>().Where(b => b.IsVisible && b.IsEnabled && b.IsTabStop).ToArray();
            var summaries = clientButtons.Where(b => b.Name is "CoopClientSummary" or "RemoteClientDetails" or "MobileClientSummary").ToArray();
            Require(summaries.Length == 4, "Client cards expose four accessible summaries.");
            foreach (var summary in summaries)
            {
                Require(summary.Focus(), "Client details can receive keyboard focus.");
                SendKey(window, 0x0d);
                var details = (TextBlock)((Panel)summary.Parent).Children[1];
                Require(details.IsVisible, "Enter opens the client details.");
                SendKey(window, 0x09);
                var download = clientButtons[Array.IndexOf(clientButtons, summary) + 1];
                Require(download.IsKeyboardFocused && download.Name.StartsWith("Download"), "Tab leads from details to download.");
                RequireCue(download);
                SendShiftTab(window);
                Require(summary.IsKeyboardFocused, "Shift+Tab returns to the client summary.");
                RequireCue(summary);
                Click(summary);
                summary.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Pump();
                Require(!details.IsVisible && VisibleCue(summary) == null, "A mouse click hides the cue and closes the client details.");
            }
        }
        finally { typeof(PluginRepositoryPage).GetMethod("OnPageDeactivated", flags)!.Invoke(repository, null); }
    }

    private static void VerifyControls(Application app, Window window)
    {
        var first = new Button { Content = "Keyboard start" };
        var text = new TextBox { Text = "Editable field" };
        var password = new PasswordBox();
        var toggle = new ToggleButton { Content = "Toggle" };
        var check = new CheckBox { Content = "Check" };
        var row = new ListBoxItem { Content = "First row" };
        var list = new ListBox { Items = { row, new ListBoxItem { Content = "Second row" } } };
        var combo = new ComboBox { Items = { new ComboBoxItem { Content = "Choice A" }, new ComboBoxItem { Content = "Choice B" } } };
        var expander = new Expander { Header = "Native expander", Content = new TextBlock { Text = "Detail" } };
        var scroll = new ScrollViewer
        {
            Focusable = true, IsTabStop = true, Height = 90,
            Content = new Border { Height = 420, Background = Brushes.Transparent }
        };
        var dynamicButton = new Button { Content = "Added in code" };
        var table = new DataGrid { Height = 75, AutoGenerateColumns = false, IsReadOnly = true, ItemsSource = new[] { "Cell" } };
        table.Columns.Add(new DataGridTextColumn { Header = "Column", Binding = new Binding() });
        var controls = new FrameworkElement[] { first, text, password, toggle, check, list, combo, expander, scroll, dynamicButton, table };
        var panel = new StackPanel { Background = Brushes.Transparent, Margin = new Thickness(12) };
        foreach (var control in controls) panel.Children.Add(control);
        window.Content = panel;
        Pump();

        // Tab is authoritative for navigating into the first editable control.
        Require(first.Focus(), "The control test surface takes focus.");
        SendKey(window, 0x09);
        Require(text.IsKeyboardFocused, "Tab reaches an editable field.");
        RequireCue(text);
        app.Resources["DesktopAccent"] = Brushes.Navy;
        Pump();
        Require(Equals(RequireCue(text).BorderBrush, Brushes.Navy), "The cue tracks the actual theme brush.");
        Click(text);
        Require(text.IsKeyboardFocused && VisibleCue(text) == null, "A mouse-focused field retains the caret without an extra border.");
        SendKey(window, 0x41);
        SendKey(window, 0x25); // Left within text moves the caret, not keyboard focus.
        Require(!KeyboardFocusPresentation.Current.FromKeyboard && VisibleCue(text) == null,
            "Typing into a clicked field leaves its focus border hidden.");

        SendKey(window, 0x09);
        Require(password.IsKeyboardFocused, "Tab reaches the password field.");
        RequireCue(password);
        VerifyCue(toggle);
        VerifyCue(check);
        VerifyCue(row);
        SendKey(window, 0x28);
        Require(list.ItemContainerGenerator.ContainerFromIndex(1) is ListBoxItem next &&
                next.IsKeyboardFocused && VisibleCue(next) != null, "Down moves the focus cue to the next list item.");

        expander.ApplyTemplate();
        var header = (ToggleButton)expander.Template.FindName("HeaderSite", expander);
        VerifyCue(header);
        Require(ReferenceEquals(header.FocusVisualStyle, app.FindResource(SystemParameters.FocusVisualStyleKey)),
            "The native Expander header uses the application style.");
        VerifyCue(combo);
        SendKey(window, 0x73); // F4 opens the dropdown.
        Require(combo.IsDropDownOpen, "The keyboard can open the combo popup.");
        SendKey(window, 0x28);
        var choice = combo.Items.OfType<ComboBoxItem>().SingleOrDefault(item => item.IsHighlighted);
        Require(choice is { IsKeyboardFocused: true } && VisibleCue(choice) != null,
            "The combo popup highlights the focused keyboard choice.");
        combo.IsDropDownOpen = false;
        Pump();

        VerifyCue(scroll);
        var marker = RequireCue(scroll);
        Require(marker.Width == 16 && marker.Height == 3 && marker.BorderThickness == new Thickness(0),
            "A keyboard-scrollable region uses a compact marker instead of a perimeter.");
        SendKey(window, 0x22); // Page Down.
        Pump();
        Require(scroll.VerticalOffset > 0, "Page Down still scrolls the focused region.");
        Click(scroll);
        Require(VisibleCue(scroll) == null, "Mouse click leaves no scrolling-region marker.");
        SendKey(window, 0x09);
        Require(dynamicButton.IsKeyboardFocused, "Tab reaches the dynamically created button.");
        RequireCue(dynamicButton);

        table.UpdateLayout();
        var cell = Visuals(table).OfType<DataGridCell>().First();
        VerifyCue(cell);

        var menuItem = new MenuItem { Header = "Context option" };
        var menu = new ContextMenu { PlacementTarget = dynamicButton, Items = { menuItem }, IsOpen = true };
        Pump();
        VerifyCue(menuItem);
        menu.IsOpen = false;
        Pump();
    }

    private static void VerifyDialog(Window owner)
    {
        VerifyDialogFrame(owner, new AppDialog("Focus test", "Keyboard verification", confirmation: true));
        VerifyDialogFrame(owner, new LogoffConfirmWindow("Test", "example", 1));
        VerifyDialogFrame(owner, new RdpAddressWindow(new SoulLink.Models.Account { UserName = "example" }));
    }

    private static void VerifyDialogFrame(Window owner, Window dialog)
    {
        dialog.Owner = owner;
        dialog.ShowInTaskbar = false;
        dialog.WindowStartupLocation = WindowStartupLocation.Manual;
        dialog.Left = -10000;
        dialog.Top = -10000;
        try
        {
            dialog.Show();
            Pump();
            Require(dialog.AllowsTransparency && dialog.Background is SolidColorBrush { Color.A: 0 }
                && ((Border)dialog.FindName("DialogFrame")).Clip is RectangleGeometry { RadiusX: > 0 },
                "The rounded dialog must not expose an opaque rectangular window behind its frame.");
            if (dialog is not AppDialog) return;
            var cancel = (Button)dialog.FindName("CancelButton");
            var ok = (Button)dialog.FindName("OkButton");
            Require(cancel.IsKeyboardFocused, "The confirmation dialog initially focuses Cancel.");
            SendKey(dialog, 0x09);
            Require(ok.IsKeyboardFocused, "Tab reaches the dialog confirmation.");
            RequireCue(ok);
        }
        finally { dialog.Close(); }
    }

    private static void VerifyCue(FrameworkElement element)
    {
        Require(element.Focus(), "Cannot focus " + element.GetType().Name);
        Pump();
        RequireCue(element);
    }

    private static Border RequireCue(FrameworkElement element)
        => VisibleCue(element) ?? throw new InvalidOperationException("Missing keyboard cue for " + element.GetType().Name + ".");

    private static Border? VisibleCue(FrameworkElement element)
    {
        Style style = (Style)Application.Current.FindResource("KeyboardFocusCue");
        var adorners = AdornerLayer.GetAdornerLayer(element)?.GetAdorners(element) ?? Array.Empty<Adorner>();
        var visuals = adorners.SelectMany(Visuals).ToArray();
        Require(!visuals.OfType<Shape>().Any(shape => shape.StrokeDashArray?.Count > 0),
            "A dashed platform adorner is present on " + element.GetType().Name);
        return visuals.OfType<Border>().FirstOrDefault(border => border.IsVisible && ReferenceEquals(border.Style, style));
    }

    private static IEnumerable<DependencyObject> Visuals(DependencyObject root)
    {
        yield return root;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var item in Visuals(VisualTreeHelper.GetChild(root, i)))
                yield return item;
    }

    private static T Find<T>(FrameworkElement root, string name) where T : FrameworkElement
        => root.FindName(name) as T ?? throw new InvalidOperationException("Missing " + name + ".");

    private static void SendKey(Window window, uint virtualKey)
    {
        Post(window, KeyDown, virtualKey, 1);
        Post(window, KeyUp, virtualKey, unchecked((int)0xc0000001));
        Pump();
    }

    private static void SendShiftTab(Window window)
    {
        // Set input state for this test thread only. SendKey posts solely to the test HWND.
        byte[] state = new byte[256];
        if (!GetKeyboardState(state)) throw new Win32Exception();
        var saved = (byte[])state.Clone();
        state[0x10] = state[0xa0] = 0x80;
        if (!SetKeyboardState(state)) throw new Win32Exception();
        try { SendKey(window, 0x09); }
        finally { if (!SetKeyboardState(saved)) throw new Win32Exception(); }
    }

    private static void Click(FrameworkElement element)
    {
        // Stage the routed pointer input in the test HWND without moving the user's cursor.
        bool routed = false;
        MouseButtonEventHandler handler = (_, _) => routed = true;
        element.AddHandler(Mouse.PreviewMouseDownEvent, handler, handledEventsToo: true);
        InputManager.Current.ProcessInput(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = Mouse.PreviewMouseDownEvent,
            Source = element
        });
        element.RemoveHandler(Mouse.PreviewMouseDownEvent, handler);
        Pump();
        Require(routed, "Pointer input reached " + element.GetType().Name);
    }

    private static void Post(Window window, uint message, uint wParam, int lParam)
    {
        nint handle = new WindowInteropHelper(window).Handle;
        if (!PostMessage(handle, message, wParam, lParam)) throw new Win32Exception();
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void Require(bool result, string text)
    {
        if (!result) throw new InvalidOperationException(text);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKeyboardState([Out] byte[] state);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKeyboardState(byte[] state);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint handle, uint message, nuint wParam, nint lParam);
}
