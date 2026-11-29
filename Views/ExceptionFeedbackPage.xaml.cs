using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using SoulLink.Services;

namespace SoulLink.Views
{
    public partial class ExceptionFeedbackPage : UserControl
    {
        private CheckBox[] _recipients = Array.Empty<CheckBox>();
        private bool _syncingSelection;
        private bool _busy;
        private bool? _manualUsedToday;
        private (Guid EventId, string[] Developers)? _manualAttempt;
        private long _lastDeveloperBurst;
        private IDisposable? _refreshSubscription;

        public ExceptionFeedbackPage()
        {
            InitializeComponent();
            AutomaticRules.Text = string.Join(Environment.NewLine,
                $"茶包版 BGI（版本含 {BgiLogParser.TeaBagVersionMarker}）的报错 → {ExceptionFeedback.TeaBagDeveloper}",
                BgiLogParser.CombatStrategyUnknownMethod + " → " + ExceptionFeedback.CombatStrategyDeveloper,
                BgiLogParser.RouteStuckRetryText + " → " + ExceptionFeedback.RouteStuckDeveloper,
                BgiLogParser.RouteStuckEscapeText + " → " + ExceptionFeedback.RouteStuckDeveloper,
                BgiLogParser.CatMentionText + " → " + ExceptionFeedback.CatMentionDeveloper,
                BgiLogParser.SkipInteractionText + " → " + ExceptionFeedback.SkipInteractionDeveloper);
        }

        internal void OnPageActivated()
        {
            SetSelectionCount();
            ShowNickname();
            _refreshSubscription ??= TickHub.Register("异常反馈榜单", 3600, () => _ = RefreshAsync());
            _ = RefreshAsync();
        }

        internal void OnPageDeactivated()
        {
            _refreshSubscription?.Dispose();
            _refreshSubscription = null;
            DeveloperEffects.Children.Clear();
        }

        private void DeveloperLeaderboard_MouseEnter(object sender, MouseEventArgs e)
        {
            DeveloperEffects.Children.Clear();
            double width = DeveloperEffects.ActualWidth;
            double height = DeveloperEffects.ActualHeight;
            long now = Environment.TickCount64;
            if (!SystemParameters.ClientAreaAnimation || width <= 80 || height <= 60
                || now - _lastDeveloperBurst < 350) return;
            _lastDeveloperBurst = now;

            const int count = 18;
            var origin = e.GetPosition(DeveloperEffects);
            double originX = Math.Clamp(origin.X, width * 0.25, width * 0.75);
            double originY = Math.Clamp(origin.Y, 36, height * 0.66);
            for (int index = 0; index < count; index++)
            {
                double spread = (index / (count - 1d) * 2 - 1) * Math.Min(220, width * 0.48);
                double lift = Math.Min(originY + 10, 48 + (index % 6) * 13);
                double seconds = 1.12 + (index % 5) * 0.12;
                var delay = TimeSpan.FromMilliseconds(index % 6 * 54);
                var duration = TimeSpan.FromSeconds(seconds);
                var motion = new TranslateTransform();
                var text = new TextBlock
                {
                    Text = "杂鱼💖~",
                    FontSize = 16 + (index % 3) * 3,
                    FontWeight = FontWeights.SemiBold,
                    Opacity = 0,
                    RenderTransform = motion,
                };
                text.SetResourceReference(TextBlock.ForegroundProperty, "DesktopAccent");
                Canvas.SetLeft(text, originX - 16);
                Canvas.SetTop(text, originY);
                DeveloperEffects.Children.Add(text);

                var fall = new DoubleAnimationUsingKeyFrames { BeginTime = delay, Duration = new Duration(duration) };
                fall.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)));
                fall.KeyFrames.Add(new SplineDoubleKeyFrame(-lift, KeyTime.FromPercent(0.33), new KeySpline(0.1, 0.45, 0.36, 1)));
                fall.KeyFrames.Add(new SplineDoubleKeyFrame(height - originY + 18, KeyTime.FromPercent(1), new KeySpline(0.55, 0, 0.85, 0.45)));
                fall.Completed += (_, _) => DeveloperEffects.Children.Remove(text);
                motion.BeginAnimation(TranslateTransform.YProperty, fall);
                motion.BeginAnimation(TranslateTransform.XProperty,
                    new DoubleAnimation(0, spread, new Duration(duration)) { BeginTime = delay });
                var fade = new DoubleAnimationUsingKeyFrames { BeginTime = delay, Duration = new Duration(duration) };
                fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)));
                fade.KeyFrames.Add(new LinearDoubleKeyFrame(0.7, KeyTime.FromPercent(0.2)));
                fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
                text.BeginAnimation(OpacityProperty, fade);
            }
        }

        private void DeveloperLeaderboard_MouseLeave(object sender, MouseEventArgs e) => DeveloperEffects.Children.Clear();

        private void SelectAll_Click(object sender, RoutedEventArgs e)
        {
            if (!SelectAllButton.IsEnabled) return;
            var image = new BitmapImage(new Uri("pack://application:,,,/Assets/ExceptionFeedbackSelectAll.jpg"));
            var dialog = new AppDialog("你这也太贪心了吧？", "", illustration: image)
            {
                Owner = Window.GetWindow(this),
            };
            dialog.ShowDialog();
        }

        private void Recipient_Changed(object sender, RoutedEventArgs e)
        {
            if (_syncingSelection || !Recipients.IsEnabled) return;
            var selected = _recipients.Where(recipient => recipient.IsChecked == true).ToArray();
            if (selected.Length > ExceptionFeedback.MaxDevelopers)
            {
                _syncingSelection = true;
                ((CheckBox)sender).IsChecked = false;
                _syncingSelection = false;
                return;
            }
            App.Config.Settings.FeedbackDevelopers = selected.Select(recipient => (string)recipient.Content).ToArray();
            ConfigStore.Save(App.Config);
            SetSelectionCount();
        }

        private void SetSelectionCount()
        {
            SelectionCount.Text = $"选出你最想撅的人！ · 已选 {_recipients.Count(recipient => recipient.IsChecked == true)} / {ExceptionFeedback.MaxDevelopers}";
            UpdateManualButton();
        }

        private void UpdateRoster(string[] roster)
        {
            if (!_recipients.Select(box => (string)box.Content).SequenceEqual(roster))
            {
                var selected = App.Config.Settings.FeedbackDevelopers ?? Array.Empty<string>();
                var eligible = selected.Where(roster.Contains).Distinct().Take(ExceptionFeedback.MaxDevelopers).ToArray();
                Recipients.Children.Clear();
                _recipients = roster.Select(name =>
                {
                    var checkBox = new CheckBox { Content = name, IsChecked = eligible.Contains(name) };
                    checkBox.Checked += Recipient_Changed;
                    checkBox.Unchecked += Recipient_Changed;
                    Recipients.Children.Add(checkBox);
                    return checkBox;
                }).ToArray();
                if (!selected.SequenceEqual(eligible))
                {
                    App.Config.Settings.FeedbackDevelopers = eligible;
                    ConfigStore.Save(App.Config);
                }
            }
            RosterEmpty.Text = "暂无可选名单";
            RosterEmpty.Visibility = roster.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            SetSelectionCount();
        }

        private void ShowNickname()
        {
            string nickname = App.Config.Settings.FeedbackNickname;
            bool bound = !string.IsNullOrWhiteSpace(nickname);
            NicknameLabel.Text = bound ? "发送者 · " + nickname : "发送者昵称（仅可绑定一次）";
            NicknameEditor.Visibility = bound ? Visibility.Collapsed : Visibility.Visible;
            Recipients.IsEnabled = bound;
            SelectAllButton.IsEnabled = bound;
        }

        private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

        private async Task RefreshAsync()
        {
            if (_busy) return;
            SetBusy(true);
            try
            {
                var data = await ExceptionFeedback.LoadAsync();
                if (!data.Ok)
                {
                    FeedbackStatus.Text = data.Message ?? "刷新失败。";
                    return;
                }
                ExceptionFeedback.RememberNickname(data.Nickname);
                ShowNickname();
                _manualUsedToday = data.ManualUsedToday;
                if (data.Roster != null) UpdateRoster(data.Roster);
                DeveloperLeaders.ItemsSource = data.Developers;
                SenderLeaders.ItemsSource = data.Senders;
                DeveloperEmpty.Visibility = data.Developers is { Length: > 0 } ? Visibility.Collapsed : Visibility.Visible;
                SenderEmpty.Visibility = data.Senders is { Length: > 0 } ? Visibility.Collapsed : Visibility.Visible;
                FeedbackStatus.Text = "更新于 " + DateTime.Now.ToString("HH:mm");
            }
            finally { SetBusy(false); }
        }

        private async void Bind_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || !string.IsNullOrEmpty(App.Config.Settings.FeedbackNickname)) return;
            string nickname = NicknameInput.Text.Trim();
            if (nickname.Length == 0)
            {
                FeedbackStatus.Text = "请输入发送者昵称。";
                return;
            }
            if (new AppDialog("绑定发送者昵称", $"绑定后无法修改。使用「{nickname}」？", confirmation: true, rounded: true)
                { Owner = Window.GetWindow(this) }.ShowDialog() != true) return;

            SetBusy(true);
            try
            {
                var reply = await ExceptionFeedback.BindAsync(nickname);
                ExceptionFeedback.RememberNickname(reply.Nickname ?? (reply.Ok ? nickname : null));
                ShowNickname();
                FeedbackStatus.Text = reply.Ok ? "昵称已绑定。" : reply.Message ?? "绑定失败。";
            }
            finally { SetBusy(false); }
        }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            RefreshButton.IsEnabled = !busy;
            BindButton.IsEnabled = !busy;
            UpdateManualButton();
        }

        private void UpdateManualButton()
        {
            bool bound = !string.IsNullOrWhiteSpace(App.Config.Settings.FeedbackNickname);
            bool selected = _recipients.Any(recipient => recipient.IsChecked == true);
            ManualButton.IsEnabled = !_busy && bound && selected && _manualUsedToday == false;
            ManualButton.ToolTip = _manualUsedToday == true ? "今天已手动撅过，次日可再提交。"
                : !bound ? "请先绑定发送者昵称。"
                : !selected ? "请先勾选要手动撅的人。"
                : _manualUsedToday == null ? "请刷新以获取今日额度。"
                : "每天可手动提交一次。";
        }

        private async void Manual_Click(object sender, RoutedEventArgs e)
        {
            if (!ManualButton.IsEnabled) return;
            var selected = _recipients.Where(recipient => recipient.IsChecked == true)
                .Select(recipient => (string)recipient.Content).ToArray();
            if (_manualAttempt is not { } pending || !selected.SequenceEqual(pending.Developers))
                _manualAttempt = (Guid.NewGuid(), selected);
            var attempt = _manualAttempt.Value;
            SetBusy(true);
            ExceptionFeedback.Dashboard reply;
            try
            {
                reply = await ExceptionFeedback.SubmitManualAsync(attempt.EventId, attempt.Developers);
                if (reply.Ok || reply.ManualUsedToday == true)
                {
                    _manualUsedToday = reply.ManualUsedToday ?? true;
                    _manualAttempt = null;
                }
            }
            finally { SetBusy(false); }

            if (reply.Ok) await RefreshAsync();
            FeedbackStatus.Text = reply.Ok
                ? _manualUsedToday == false ? "上一条手动反馈已记录，今天仍可提交一次。" : "手动撅成功，今日额度已用。"
                : reply.Message ?? "手动撅提交失败。";
        }
    }
}
