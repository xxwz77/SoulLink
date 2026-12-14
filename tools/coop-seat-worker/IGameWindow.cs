namespace SoulLink.CoopSeat;

internal interface IGameWindow : IGameFrame
{
    void SuspendCapture() { }
    OpenCvSharp.Mat CaptureFresh() => Capture();
    void KeyDown(string key);
    void KeyUp(string key);
    void Press(string key);
    void Move(int dx, int dy);
    void Click(int x, int y);
    void MouseDown(string button);
    void MouseUp(string button);
    void Wheel(int delta);
    void ReleaseAll();
    void MoveTo(int x, int y);
    void MoveDragTo(int x, int y) => MoveTo(x, y);
    void InputText(string value);
    Task ReturnMainAsync(CancellationToken ct, TimeSpan? limit = null);
}
