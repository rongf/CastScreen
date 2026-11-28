namespace CastScreen.AirPlay.FairPlay;

/// <summary>FairPlay 移植代码用到的小工具函数。</summary>
internal static class FpUtil
{
    public static byte[] CopyOfRange(byte[] src, int start, int end)
    {
        var dest = new byte[end - start];
        Array.Copy(src, start, dest, 0, dest.Length);
        return dest;
    }

    /// <summary>交换数组中两个 4 字节整数（小端）。</summary>
    public static void Swap(byte[] arr, int idxA, int idxB)
    {
        Span<byte> tmp = stackalloc byte[4];
        arr.AsSpan(idxA, 4).CopyTo(tmp);
        arr.AsSpan(idxB, 4).CopyTo(arr.AsSpan(idxA, 4));
        tmp.CopyTo(arr.AsSpan(idxB, 4));
    }
}
