using System;
using System.Collections.Generic;
using System.Threading;

namespace Ember;

public static class TuringProtocol
{
    public const int Width = 480, Height = 320;
    public const byte CmdReset = 101, CmdScreenOff = 108, CmdScreenOn = 109, CmdBrightness = 110, CmdOrientation = 121, CmdBitmap = 197;
    public const int Chunk = 16384;

    public static void Pack(Span<byte> b, int x, int y, int ex, int ey, byte cmd)
    {
        b[0] = (byte)(x >> 2);
        b[1] = (byte)(((x & 3) << 6) + (y >> 4));
        b[2] = (byte)(((y & 15) << 4) + (ex >> 6));
        b[3] = (byte)(((ex & 63) << 2) + (ey >> 8));
        b[4] = (byte)(ey & 255);
        b[5] = cmd;
    }

    public static void PackOrientation(Span<byte> b, bool flip)
    {
        Pack(b, 0, 0, 0, 0, CmdOrientation);
        b[6] = (byte)((flip ? 3 : 2) + 100);
        b[7] = Width >> 8; b[8] = Width & 255;
        b[9] = Height >> 8; b[10] = Height & 255;
    }
}

public interface ILcdTransport : IDisposable
{
    bool IsOpen { get; }
    string? Port { get; }
    List<string> FindPorts();
    void Open(string port);
    void Close();
    void ScreenOn();
    void ScreenOff();
    void Reset();
    void SetBrightness(int pct);
    void SetOrientation(bool flip);
    void Blit(int x, int y, int w, int h, ReadOnlySpan<byte> rgb565le);
}

public interface ISensorProvider : IDisposable
{
    Snapshot Current { get; }
    SensorInfo[] Raw { get; }
    string LhmStatus { get; }
    void Start();
    void Reinit();
}

public interface IMediaProvider
{
    void Poll(Dictionary<string, double> v, Dictionary<string, string> s);
}

public interface IPacer
{
    void Wait(double seconds, WaitHandle wake);
}

public sealed class DefaultPacer : IPacer
{
    public void Wait(double seconds, WaitHandle wake) => wake.WaitOne(TimeSpan.FromSeconds(seconds));
}
