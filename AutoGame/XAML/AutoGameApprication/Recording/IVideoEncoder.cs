namespace AutoGameApprication.Recording
{
    /// <summary>動画ファイルに 1 枚ずつ画像を書き込む仕組み。VideoRecorder から使う。</summary>
    public interface IVideoEncoder : IDisposable
    {
        /// <summary>
        /// NV12（BT.709）の画像を 1 枚渡す。書き込みが追いついていなければ false を返し、その画像は捨てる（待たない）。
        /// 途中で書き込めなくなっていたら例外を投げる。
        /// </summary>
        bool TryWrite(ReadOnlySpan<byte> nv12, TimeSpan timestamp, TimeSpan duration);

        /// <summary>残りを書き込み、再生できるファイルにして閉じる。失敗したら例外を投げる。</summary>
        void Finish();
    }

    /// <param name="Width">幅（偶数）。</param>
    /// <param name="Height">高さ（偶数）。</param>
    public sealed record VideoFormat(int Width, int Height, int FramesPerSecond)
    {
        public int Nv12Length => Width * Height * 3 / 2;

        /// <summary>1 秒あたりのビット数。1920x1080・30fps で約 8 Mbps（1 分で約 60MB）。</summary>
        public uint Bitrate => (uint)(Width * (long)Height * FramesPerSecond * 0.13);
    }
}
