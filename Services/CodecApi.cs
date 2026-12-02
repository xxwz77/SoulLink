using System;
using System.Runtime.InteropServices;
using SharpGen.Runtime;

namespace SoulLink.Services
{
    /// <summary>
    /// ICodecAPI 手写互操作（Vortice.MediaFoundation 3.8.3 未绑定 ICodecAPI）。
    ///
    /// IID 和方法顺序取自 Windows SDK 的 icodecapi.h。
    /// </summary>
    [Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da")]
    internal sealed class CodecApi : ComObject
    {
        private const short VT_UI4 = 19;
        private const short VT_BOOL = 11;

        // CODECAPI GUID（与 ffmpeg mf_utils.h 完全一致）
        public static readonly Guid AVLowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
        public static readonly Guid AVEncMPVDefaultBPictureCount = new("8d390aac-dc5c-4200-b57f-814d04babab2");
        public static readonly Guid AVEncVideoForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");
        public static readonly Guid AVEncCommonRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
        public static readonly Guid AVEncCommonMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
        public static readonly Guid AVEncCommonMaxBitRate = new("0f9652a7-8a6c-4a0b-8b0a-a86d3a4c4d00");  // 待核（不用于本轮）
        public static readonly Guid AVEncCommonBufferSize = new("0db96574-b6a4-4c8c-8109-3770d27e11f2");  // 待核（不用于本轮）

        public CodecApi(IntPtr nativePointer) : base(nativePointer) { }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ValueDelegate(IntPtr self, ref Guid name, IntPtr value);

        public int Set(Guid name, IntPtr variant) => Invoke(9, name, variant);

        private int Invoke(int slot, Guid name, IntPtr variant)
        {
            IntPtr vtbl = Marshal.ReadIntPtr(NativePointer);
            var call = Marshal.GetDelegateForFunctionPointer<ValueDelegate>(Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size));
            return call(NativePointer, ref name, variant);
        }

        private static IntPtr Variant(short type, int value)
        {
            int size = IntPtr.Size == 8 ? 24 : 16;
            IntPtr p = Marshal.AllocHGlobal(size);
            Marshal.Copy(new byte[size], 0, p, size);
            Marshal.WriteInt16(p, type);
            Marshal.WriteInt32(p, 8, value);
            return p;
        }

        /// <summary>SetValue 静默降级：失败只返回 HRESULT，不抛、不报错。</summary>
        public static int TrySet(CodecApi? api, Guid key, uint value, string label, Action<string>? log = null)
            => TrySet(api, key, VT_UI4, unchecked((int)value), label, log);

        public static int TrySetBoolean(CodecApi? api, Guid key, bool value, string label, Action<string>? log = null)
            => TrySet(api, key, VT_BOOL, value ? 0xffff : 0, label, log);

        private static int TrySet(CodecApi? api, Guid key, short type, int value, string label, Action<string>? log)
        {
            if (api == null || api.NativePointer == IntPtr.Zero) return -1;
            IntPtr variant = Variant(type, value);
            try
            {
                int hr = api.Set(key, variant);
                if (hr < 0 && log != null) log("[codecapi] " + label + "=0x" + hr.ToString("X8") + "（静默降级，不阻塞）");
                return hr;
            }
            finally { Marshal.FreeHGlobal(variant); }
        }
    }
}
