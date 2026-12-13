using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace SoulLink.Views
{
    /// <summary>应用统一的深色玻璃确认/信息框，不再暴露系统 MessageBox。</summary>
    public partial class AppDialog : Window
    {
        public AppDialog(string title, string message, bool confirmation = false, bool danger = false,
            ImageSource? illustration = null, bool rounded = false)
        {
            InitializeComponent();
            Title = title;
            TitleText.Text = title;
            MessageText.Text = message;
            if (rounded || illustration != null)
            {
                DialogSurface.Margin = new Thickness(0);
                DialogSurface.Effect = null;
            }
            SoulLink.Services.Dialogs.ClipRoundedFrame(DialogFrame);
            if (illustration != null)
            {
                Illustration.Source = illustration;
                Illustration.Visibility = Visibility.Visible;
                if (string.IsNullOrEmpty(message)) MessageText.Visibility = Visibility.Collapsed;
            }
            CancelButton.Visibility = confirmation ? Visibility.Visible : Visibility.Collapsed;
            if (danger)
            {
                OkButton.Style = (Style)FindResource("DangerButton");
                OkButton.Content = "移除";
                IconText.Text = "\uE74D";
                IconText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "RoseBrush");
            }
            Loaded += (_, __) => (confirmation ? CancelButton : OkButton).Focus();
        }

        private void DragArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            try { DragMove(); } catch { }
        }
        private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;
        private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

        internal void SetConfirmationAction(string action)
        {
            OkButton.Content = action;
            OkButton.IsDefault = false;
        }

        internal void OfferCleanup(string action)
        {
            CancelButton.Content = "保留数据";
            SetConfirmationAction(action);
            Width = 550;
        }

        internal System.Windows.Controls.CheckBox AddCleanupChoice(string label, bool selected)
        {
            CleanupScroll.Visibility = Visibility.Visible;
            var check = new System.Windows.Controls.CheckBox
            {
                Content = new System.Windows.Controls.TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                IsChecked = selected, Margin = new Thickness(0, 5, 0, 5)
            };
            CleanupList.Children.Add(check);
            return check;
        }
    }
}
