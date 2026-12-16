using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Ember;

/// Unix domain socket IPC for single-instance activation and CLI control (--next-screen, --theme, --quit, etc.).
public sealed class LinuxIpc : IDisposable
{
    public static string SocketPath
    {
        get
        {
            var run = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            return !string.IsNullOrEmpty(run)
                ? Path.Combine(run, "ember.sock")
                : $"/tmp/ember-{Environment.UserName}.sock";
        }
    }

    Socket? server;
    CancellationTokenSource? cts;

    public static bool SendCommand(string cmd)
    {
        if (!File.Exists(SocketPath)) return false;
        try
        {
            using var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            s.Connect(new UnixDomainSocketEndPoint(SocketPath));
            var data = Encoding.UTF8.GetBytes(cmd + "\n");
            s.Send(data);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// Sends a command and waits briefly for a one-line reply. Null when nothing is listening or the running
    /// instance doesn't answer (older versions never did).
    public static string? Query(string cmd, int timeoutMs = 1000)
    {
        if (!File.Exists(SocketPath)) return null;
        try
        {
            using var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified) { ReceiveTimeout = timeoutMs };
            s.Connect(new UnixDomainSocketEndPoint(SocketPath));
            s.Send(Encoding.UTF8.GetBytes(cmd + "\n"));
            using var sr = new StreamReader(new NetworkStream(s, ownsSocket: false), Encoding.UTF8);
            return sr.ReadLine()?.Trim();
        }
        catch
        {
            return null;
        }
    }

    /// The handler's return value, if not null, is written back to the client as one line.
    public void Start(Func<string, string?> onCommand)
    {
        try { if (File.Exists(SocketPath)) File.Delete(SocketPath); } catch { }
        server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        server.Bind(new UnixDomainSocketEndPoint(SocketPath));
        server.Listen(8);
        cts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (!cts.Token.IsCancellationRequested)
            {
                try
                {
                    using var client = await server.AcceptAsync(cts.Token);
                    using var stream = new NetworkStream(client, ownsSocket: false);
                    using var sr = new StreamReader(stream, Encoding.UTF8);
                    var line = await sr.ReadLineAsync(cts.Token);
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var reply = onCommand(line.Trim());
                    if (reply != null) await stream.WriteAsync(Encoding.UTF8.GetBytes(reply + "\n"), cts.Token);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception e) { Log.Warn("ipc: " + e.Message); }
            }
        }, cts.Token);
    }

    public void Dispose()
    {
        cts?.Cancel();
        try { server?.Close(); } catch { }
        try { if (File.Exists(SocketPath)) File.Delete(SocketPath); } catch { }
    }
}

/// Manages user-level systemd service (~/.config/systemd/user/ember.service) or XDG autostart.
public static class LinuxAutostart
{
    static string ServicePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".config", "systemd", "user", "ssca.service");

    static string DesktopAutostartPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".config", "autostart", "ssca.desktop");

    public static bool Exists() => File.Exists(ServicePath) || File.Exists(DesktopAutostartPath);

    public static bool Enable()
    {
        try
        {
            var exe = Environment.ProcessPath ?? "ember";
            Directory.CreateDirectory(Path.GetDirectoryName(DesktopAutostartPath)!);
            File.WriteAllText(DesktopAutostartPath, $"""
                [Desktop Entry]
                Type=Application
                Name=SSCA
                Comment=Turing Smart Screen 3.5" monitor
                Exec="{exe}" --autostart
                Icon=ssca
                Terminal=false
                Categories=System;Monitor;
                X-GNOME-Autostart-enabled=true
                """);
            return true;
        }
        catch (Exception e) { Log.Error("autostart enable", e); return false; }
    }

    public static bool Disable()
    {
        try
        {
            if (File.Exists(DesktopAutostartPath)) File.Delete(DesktopAutostartPath);
            if (File.Exists(ServicePath)) File.Delete(ServicePath);
            return true;
        }
        catch (Exception e) { Log.Error("autostart disable", e); return false; }
    }
}
