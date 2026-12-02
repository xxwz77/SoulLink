namespace SoulLink.Controls
{
    /// <summary>画面鼠标操作模式。</summary>
    public enum ConsoleInputMode
    {
        /// <summary>自由视角：向远端发送相对鼠标位移。</summary>
        FreeLook = 0,

        /// <summary>指针模式：绝对定位，可以精确点击画面任意位置。</summary>
        Pointer = 1
    }
}
