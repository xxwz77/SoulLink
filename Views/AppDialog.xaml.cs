using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace SoulLink.Views
{
    /// <summary>应用统一的深色玻璃确认/信息框，不再暴露系统 MessageBox。</summary>
    public partial class AppDialog : Window
    {
        internal bool DeleteHistory { get; private set; }

        public AppDialog(string title, string message, bool confirmation = false, bool danger = false,
            ImageSource? illustration = null, bool rounded = false)
        {
            InitializeComponent();
            Title = title;
            TitleText.Text = title;
            MessageText.Text = message;
            if (rounded || illustration != null)
            {
                AllowsTransparency = true;
                Background = Brushes.Transparent;
                DialogSurface.Margin = new Thickness(0);
                DialogSurface.Effect = null;
                DialogFrame.SizeChanged += (_, e) =>
                {
                    var radius = DialogFrame.CornerRadius.TopLeft;
                    DialogFrame.Clip = new RectangleGeometry(new Rect(e.NewSize), radius, radius);
                };
            }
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

        internal void OfferAccountHistoryDeletion()
        {
            OkButton.Content = "保留历史并移除";
            OkButton.IsDefault = false;
            DeleteHistoryButton.Visibility = Visibility.Visible;
            Width = 550;
        }

        private void DeleteHistory_Click(object sender, RoutedEventArgs e)
        {
            DeleteHistory = true;
            DialogResult = true;
        }
    }
}
