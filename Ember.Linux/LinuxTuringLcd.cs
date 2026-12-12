using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Ember;

/// Turing Smart Screen 3.5" (rev A, USB 1a86:5722) over Linux ttyACM/ttyUSB using POSIX termios.
public sealed class LinuxTuringLcd : ILcdTransport
{
    int fd = -1;
    public string? Port { get; private set; }
    public bool IsOpen => fd >= 0;

    public List<string> FindPorts()
    {
        var list = new List<string>();
        const string ttyRoot = "/sys/class/tty";
        if (!Directory.Exists(ttyRoot)) return list;
        foreach (var dir in Directory.EnumerateDirectories(ttyRoot).OrderBy(d => d, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(dir);
            if (!name.StartsWith("ttyACM", StringComparison.Ordinal) && !name.StartsWith("ttyUSB", StringComparison.Ordinal))
                continue;
            var devLink = Path.Combine(dir, "device");
            if (!Directory.Exists(devLink)) continue;
            var cur = ResolveRealPath(devLink);
            for (int depth = 0; depth < 5 && cur != null; depth++)
            {
                var vidPath = Path.Combine(cur, "idVendor");
                var pidPath = Path.Combine(cur, "idProduct");
                if (File.Exists(vidPath) && File.Exists(pidPath))
                {
                    var vid = File.ReadAllText(vidPath).Trim();
                    var pid = File.ReadAllText(pidPath).Trim();
                    if (vid.Equals("1a86", StringComparison.OrdinalIgnoreCase) && pid.Equals("5722", StringComparison.OrdinalIgnoreCase))
                        list.Add("/dev/" + name);
                    break;
                }
                cur = Path.GetDirectoryName(cur);
            }
        }
        return list;
    }

    public static string[] SerialPortNames()
    {
        if (!Directory.Exists("/dev")) return [];
        return Directory.EnumerateFiles("/dev", "ttyACM*")
            .Concat(Directory.EnumerateFiles("/dev", "ttyUSB*"))
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToArray();
    }

    public void Open(string port)
    {
        Close();
        int f = open(port, O_RDWR | O_NOCTTY | O_CLOEXEC);
        if (f < 0)
        {
            int err = Marshal.GetLastPInvokeError();
            throw err switch
            {
                13 => new UnauthorizedAccessException(L.F("Permission denied opening {0}. Install udev rules or add user to dialout.", port)),
                16 => new IOException(L.F("{0} is in use by another program", port)),
                _ => new IOException(L.F("Cannot open {0} (errno {1})", port, err)),
            };
        }
        if (flock(f, LOCK_EX | LOCK_NB) != 0)
        {
            close(f);
            throw new IOException(L.F("{0} is in use by another program", port));
        }
        try
        {
            var tio = new Termios();
            if (tcgetattr(f, ref tio) != 0) throw new IOException($"tcgetattr {port}: errno {Marshal.GetLastPInvokeError()}");
            cfmakeraw(ref tio);
            tio.c_cflag |= CS8 | CREAD | CLOCAL | CRTSCTS;
            tio.c_cflag &= ~(PARENB | CSTOPB | CSIZE);
            tio.c_cflag |= CS8;
            cfsetispeed(ref tio, B115200);
            cfsetospeed(ref tio, B115200);
            if (tcsetattr(f, TCSANOW, ref tio) != 0) throw new IOException($"tcsetattr {port}: errno {Marshal.GetLastPInvokeError()}");
            int modem = TIOCM_DTR | TIOCM_RTS;
            ioctl(f, TIOCMBIS, ref modem);
            tcflush(f, TCIOFLUSH);
        }
        catch
        {
            close(f);
            throw;
        }
        fd = f;
        Port = port;
    }

    public void Close()
    {
        if (fd >= 0) { close(fd); fd = -1; }
    }

    public void Dispose() => Close();

    void Cmd(byte cmd, int x = 0, int y = 0, int ex = 0, int ey = 0)
    {
        Span<byte> b = stackalloc byte[6];
        TuringProtocol.Pack(b, x, y, ex, ey, cmd);
        Write(b);
    }

    public void ScreenOn() => Cmd(TuringProtocol.CmdScreenOn);
    public void Reset() => Cmd(TuringProtocol.CmdReset);
    public void ScreenOff() => Cmd(TuringProtocol.CmdScreenOff);
    public void SetBrightness(int pct) => Cmd(TuringProtocol.CmdBrightness, 255 - Math.Clamp(pct, 0, 100) * 255 / 100);

    public void SetOrientation(bool flip)
    {
        Span<byte> b = stackalloc byte[16];
        TuringProtocol.PackOrientation(b, flip);
        Write(b);
    }

    public void Blit(int x, int y, int w, int hgt, ReadOnlySpan<byte> rgb565le)
    {
        Cmd(TuringProtocol.CmdBitmap, x, y, x + w - 1, y + hgt - 1);
        Write(rgb565le);
    }

    unsafe void Write(ReadOnlySpan<byte> data)
    {
        if (fd < 0) throw new IOException(L.T("Port closed"));
        while (data.Length > 0)
        {
            int n = Math.Min(data.Length, TuringProtocol.Chunk);
            var pfd = new PollFd { fd = fd, events = POLLOUT };
            int pr = poll(ref pfd, 1, 2000);
            if (pr == 0) throw new TimeoutException(L.F("The screen stopped taking data (0/{0} B)", n));
            if (pr < 0) throw new IOException(L.F("Writing to {0} failed (errno {1})", Port, Marshal.GetLastPInvokeError()));

            int done;
            fixed (byte* p = data) done = (int)write(fd, p, (nuint)n);
            if (done < 0)
            {
                int err = Marshal.GetLastPInvokeError();
                if (err == 4 /* EINTR */) continue;
                throw new IOException(L.F("Writing to {0} failed (errno {1})", Port, err));
            }
            if (done == 0) throw new TimeoutException(L.F("The screen stopped taking data (0/{0} B)", n));
            data = data[done..];
        }
    }

    const int O_RDWR = 2, O_NOCTTY = 0x100, O_CLOEXEC = 0x80000;
    const int LOCK_EX = 2, LOCK_NB = 4;
    const int TCSANOW = 0, TCIOFLUSH = 2;
    const uint B115200 = 0x1002;
    const uint CSIZE = 0x30, CS8 = 0x30, CSTOPB = 0x40, CREAD = 0x80, PARENB = 0x100, CLOCAL = 0x800, CRTSCTS = 0x80000000u;
    const ulong TIOCMBIS = 0x5416;
    const int TIOCM_DTR = 0x002, TIOCM_RTS = 0x004;
    const short POLLOUT = 0x004;

    [StructLayout(LayoutKind.Sequential)]
    unsafe struct Termios
    {
        public uint c_iflag, c_oflag, c_cflag, c_lflag;
        public byte c_line;
        public fixed byte c_cc[32];
        public uint c_ispeed, c_ospeed;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PollFd { public int fd; public short events, revents; }

    static string? ResolveRealPath(string path)
    {
        var ptr = realpath(path, IntPtr.Zero);
        if (ptr == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUTF8(ptr); }
        finally { free(ptr); }
    }

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)] static extern IntPtr realpath(string path, IntPtr resolved);
    [DllImport("libc")] static extern void free(IntPtr ptr);
    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)] static extern int open(string path, int flags);
    [DllImport("libc", SetLastError = true)] static extern int flock(int fd, int operation);
    [DllImport("libc", SetLastError = true)] static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] static extern int tcgetattr(int fd, ref Termios tio);
    [DllImport("libc", SetLastError = true)] static extern int tcsetattr(int fd, int actions, ref Termios tio);
    [DllImport("libc", SetLastError = true)] static extern void cfmakeraw(ref Termios tio);
    [DllImport("libc", SetLastError = true)] static extern int cfsetispeed(ref Termios tio, uint speed);
    [DllImport("libc", SetLastError = true)] static extern int cfsetospeed(ref Termios tio, uint speed);
    [DllImport("libc", SetLastError = true)] static extern int tcflush(int fd, int queue);
    [DllImport("libc", SetLastError = true)] static extern int ioctl(int fd, ulong req, ref int val);
    [DllImport("libc", SetLastError = true)] static extern int poll(ref PollFd fds, nuint nfds, int timeout);
    [DllImport("libc", SetLastError = true)] static extern unsafe nint write(int fd, byte* buf, nuint count);
}
