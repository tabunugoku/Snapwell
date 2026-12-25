using Windows.Win32.System.Com;

namespace Snapwell.App.Overlay;

/// <summary>CsWin32 が struct として生成する COM ポインターの解放。</summary>
internal static unsafe class DCompComPointer
{
    /// <summary>参照を一つ返し、二重に解放しないようポインターを空にする。</summary>
    internal static void Release<T>(ref T* pointer)
        where T : unmanaged
    {
        if (pointer is not null)
        {
            ((IUnknown*)pointer)->Release();
            pointer = null;
        }
    }
}
