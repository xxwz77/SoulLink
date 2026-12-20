using System;
using System.Globalization;

namespace SoulLink.Services;

public static partial class BgiUpdater
{
    public sealed class Progress
    {
        public string Text = "";
        public int Percent = -1;
        public bool IsLog;
    }

    // 阶段权重只用于估算总进度。阶段内使用下载字节、7za 输出及已成功替换的文件数。
    // 这里的文案也会显示在远程更新任务中，不包含路径、账号或进程信息。
    internal sealed class BatchProgress(IProgress<Progress>? output, bool online) : IProgress<int>
    {
        private const int DownloadEnd = 35;
        private const int ExtractEnd = 40;
        private const int CopyEnd = 96;
        private readonly object _copyLock = new();
        private long _copied;
        private long _total;
        private int _copyStart;
        internal int Percent { get; private set; }

        private void Show(int percent, string text)
        {
            Percent = Math.Max(Percent, percent);
            output?.Report(new Progress { Percent = Percent, Text = text });
        }

        private int Installation(int percent) =>
            online ? DownloadEnd + (100 - DownloadEnd) * percent / 100 : percent;

        public void Report(int value)
        {
            int percent = Math.Clamp(value, 0, 100);
            Show(percent * DownloadEnd / 100, percent == 100 ? "正在保存已校验的更新包" : "正在下载并校验更新包");
        }

        internal void Waiting() => Show(Installation(0), "等待开始更新");
        internal void Extracting(int percent) =>
            Show(Installation(ExtractEnd * Math.Clamp(percent, 0, 99) / 100), "正在解压更新包");
        internal void Preparing(bool closeProcesses) =>
            Show(Installation(ExtractEnd), closeProcesses ? "正在关闭茶包助手和 BGI" : "正在检查 BGI 和茶包助手");
        internal void BackingUp() => Show(Installation(50), "正在备份 User 目录");

        internal void StartCopy(int files, int targets, bool backup)
        {
            _total = (long)files * targets;
            _copyStart = backup ? 60 : 50;
            Show(Installation(_copyStart), $"正在写入文件 0/{_total}");
        }

        internal void FileWritten()
        {
            // 多账号并行写入，按总百分比合并通知，避免给界面排入数千个回调。
            lock (_copyLock)
            {
                ++_copied;
                int value = Installation(_copyStart + (int)((CopyEnd - _copyStart) * Math.Min(_copied, _total) / _total));
                if (value > Percent || _copied == _total)
                    Show(value, $"已写入 {_copied}/{_total} 个文件");
            }
        }

        internal void Restarting() => Show(Percent, "正在执行更新后操作");
        internal void CleaningUp() => Show(Percent, "正在清理临时文件");

        internal Progress Result(int succeeded, int total, bool cancelled)
        {
            bool complete = !cancelled && total > 0 && succeeded == total;
            return new Progress
            {
                Percent = complete ? 100 : Percent,
                Text = cancelled ? "已停止" : complete ? "更新完成" : succeeded == 0 ? "更新失败" : "部分更新失败"
            };
        }
    }

    // 7za -bsp1 以回车刷新，例如「 42% 125 - file」。只读取行首的百分比。
    internal static int? ReadExtractionPercent(string line)
    {
        var span = line.AsSpan().TrimStart();
        int end = span.IndexOf('%');
        return end is >= 1 and <= 3 &&
            int.TryParse(span[..end], NumberStyles.None, CultureInfo.InvariantCulture, out int percent) && percent <= 100
            ? percent : null;
    }
}
