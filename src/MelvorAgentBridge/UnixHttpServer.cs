using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MelvorAgentBridge;

/// <summary>
/// Minimal HTTP/1.1 over a unix domain socket. Filesystem permissions are the authentication: the socket's
/// directory is 0700 and the socket 0600, so only the user running the game can connect. GET, and POST with a
/// small JSON body (Content-Length required, 8 KB cap for the whole request), one request per connection, every
/// path wrapped so nothing can throw out of a thread.
/// </summary>
public sealed class UnixHttpServer
{
    const int MaxRequestBytes = 8192, MaxConnections = 8, ReadTimeoutMs = 2000;
    readonly string _path;
    readonly Func<string, string, string, byte[], (int Code, byte[] Body)> _handler;
    readonly SemaphoreSlim _slots = new(MaxConnections, MaxConnections);
    Socket? _listener;

    public UnixHttpServer(string path, Func<string, string, string, byte[], (int, byte[])> handler) { _path = path; _handler = handler; }

    public bool Start()
    {
        try
        {
            string dir = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            try { File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch { }

            if (PathExists(_path))
            {
                if (IsLive(_path)) { Log.Write($"Another bridge already answers on {_path}; not starting a second one."); return false; }
                File.Delete(_path);   // stale socket from a previous run
                Log.Write("Removed a stale socket.");
            }
            var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            s.Bind(new UnixDomainSocketEndPoint(_path));
            File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            s.Listen(16);
            _listener = s;
            var t = new Thread(AcceptLoop) { IsBackground = true, Name = "melvor-agent-bridge accept" };
            t.Start();
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { _listener?.Close(); File.Delete(_path); } catch { } };
            Log.Write($"Listening on unix socket {_path}");
            return true;
        }
        catch (Exception e) { Log.Write("Server did not start (game unaffected): " + e.Message); return false; }
    }

    // File.Exists is false for socket files, so ask for the attributes instead.
    static bool PathExists(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    static bool IsLive(string path)
    {
        try
        {
            using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            probe.Connect(new UnixDomainSocketEndPoint(path));
            return true;
        }
        catch { return false; }
    }

    void AcceptLoop()
    {
        try
        {
            while (_listener != null)
            {
                Socket c;
                try { c = _listener.Accept(); }
                catch (ObjectDisposedException) { return; }
                catch (Exception e) { Log.Write("accept: " + e.Message); Thread.Sleep(200); continue; }
                if (!_slots.Wait(0)) { Respond(c, 503, Json.Error("busy")); continue; }
                Task.Run(() =>
                {
                    try { Serve(c); }
                    catch (Exception e) { Log.Write("serve: " + e.Message); }
                    finally { _slots.Release(); }
                });
            }
        }
        catch (Exception e) { Log.Write("accept loop stopped: " + e.Message); }
    }

    void Serve(Socket c)
    {
        using (c)
        {
            c.ReceiveTimeout = ReadTimeoutMs;
            c.SendTimeout = ReadTimeoutMs;
            var buf = new byte[MaxRequestBytes];
            int n = 0, headEnd = -1;
            while (n < buf.Length)
            {
                int r;
                try { r = c.Receive(buf, n, buf.Length - n, SocketFlags.None); } catch { return; }
                if (r <= 0) break;
                n += r;
                headEnd = IndexOf(buf, n, "\r\n\r\n"u8);
                if (headEnd >= 0) break;
            }
            if (headEnd < 0) { Respond(c, n >= buf.Length ? 413 : 400, Json.Error(n >= buf.Length ? "request too large" : "bad request")); return; }
            string head = Encoding.ASCII.GetString(buf, 0, headEnd);
            string[] lines = head.Split("\r\n");
            string[] parts = lines[0].Split(' ');
            if (parts.Length < 3 || !parts[2].StartsWith("HTTP/1.")) { Respond(c, 400, Json.Error("bad request")); return; }
            string method = parts[0];
            if (method != "GET" && method != "POST") { Respond(c, 405, Json.Error("only GET and POST exist")); return; }
            byte[] body = Array.Empty<byte>();
            if (method == "POST")
            {
                int len = -1;
                foreach (string l in lines)
                    if (l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) && int.TryParse(l[15..].Trim(), out int v)) len = v;
                int bodyStart = headEnd + 4;
                if (len < 0) { Respond(c, 411, Json.Error("POST needs Content-Length")); return; }
                if (bodyStart + len > buf.Length) { Respond(c, 413, Json.Error("request too large")); return; }
                while (n < bodyStart + len)
                {
                    int r;
                    try { r = c.Receive(buf, n, bodyStart + len - n, SocketFlags.None); } catch { return; }
                    if (r <= 0) { Respond(c, 400, Json.Error("body shorter than Content-Length")); return; }
                    n += r;
                }
                body = buf.AsSpan(bodyStart, len).ToArray();
            }
            string target = parts[1];
            int q = target.IndexOf('?');
            var (code, resp) = _handler(method, q < 0 ? target : target[..q], q < 0 ? "" : target[(q + 1)..], body);
            Respond(c, code, resp);
        }
    }

    static int IndexOf(byte[] buf, int n, ReadOnlySpan<byte> needle) => buf.AsSpan(0, n).IndexOf(needle);

    static void Respond(Socket c, int code, byte[] body)
    {
        try
        {
            string reason = code switch
            {
                200 => "OK", 400 => "Bad Request", 403 => "Forbidden", 404 => "Not Found", 405 => "Method Not Allowed", 409 => "Conflict",
                411 => "Length Required", 413 => "Payload Too Large", 422 => "Unprocessable Content", 423 => "Locked",
                503 => "Service Unavailable", 504 => "Gateway Timeout", _ => "Error",
            };
            byte[] head = Encoding.ASCII.GetBytes($"HTTP/1.1 {code} {reason}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
            c.Send(head);
            c.Send(body);
        }
        catch { }
    }
}
