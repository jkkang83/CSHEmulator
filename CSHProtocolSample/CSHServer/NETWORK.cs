using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CSHServer
{
    #region Frame Parser

    public interface IFrameParser
    {
        bool TryExtract(List<byte> src, out byte[] frame);
    }

    /// <summary>
    /// Client와 동일한 Protocol Parser.
    ///
    /// ASCII
    ///   CMD@...\r\n
    ///
    /// A_D
    ///   A_D@<count>@<double[count]>@\r\n
    ///
    /// A_R
    ///   A_R@<frameCount>@<Binary>@\r\n
    ///   Header : 44 byte
    ///   Normal : 9 arrays
    ///   Pseudo OMM : 17 arrays
    /// </summary>
    public sealed class DefaultFrameParser : IFrameParser
    {
        private const int AR_HEADER_SIZE = 44;
        private const int AR_NORMAL_DATA_COUNT = 9;
        private const int AR_POMM_DATA_COUNT = 17;

        public bool TryExtract(List<byte> src, out byte[] frame)
        {
            frame = null;

            if (src == null || src.Count == 0)
                return false;

            // Binary 안에 CR/LF가 존재할 수 있으므로 '@'를 먼저 확인한다.
            int at1 = IndexOfByte(src, (byte)'@', 0, src.Count);

            if (at1 < 0)
            {
                int crlf = IndexOfCRLF(src, 0);
                if (crlf < 0)
                    return false;

                frame = Take(src, crlf + 2);
                return true;
            }

            string cmd = GetAscii(src, 0, at1);

            if (cmd == "A_D")
                return TryExtractAD(src, at1, out frame);

            if (cmd == "A_R")
                return TryExtractAR(src, at1, out frame);

            int asciiCrlf = IndexOfCRLF(src, 0);
            if (asciiCrlf < 0)
                return false;

            frame = Take(src, asciiCrlf + 2);
            return true;
        }

        private bool TryExtractAD(List<byte> src, int at1, out byte[] frame)
        {
            frame = null;

            int at2 = IndexOfByte(src, (byte)'@', at1 + 1, src.Count);
            if (at2 < 0)
                return false;

            string countStr = GetAscii(src, at1 + 1, at2);

            int count;
            if (!int.TryParse(countStr, out count) || count < 0)
            {
                RemoveOneByte(src);
                return false;
            }

            long dataLength64 = (long)count * sizeof(double);
            if (dataLength64 > int.MaxValue)
            {
                RemoveOneByte(src);
                return false;
            }

            int dataStart = at2 + 1;
            int tailPos = dataStart + (int)dataLength64;

            if (src.Count < tailPos + 3)
                return false;

            if (!IsTail(src, tailPos))
            {
                RemoveOneByte(src);
                return false;
            }

            frame = Take(src, tailPos + 3);
            return true;
        }

        private bool TryExtractAR(List<byte> src, int at1, out byte[] frame)
        {
            frame = null;

            int at2 = IndexOfByte(src, (byte)'@', at1 + 1, src.Count);
            if (at2 < 0)
                return false;

            string frameCountStr = GetAscii(src, at1 + 1, at2);

            int frameCount;
            if (!int.TryParse(frameCountStr, out frameCount) || frameCount <= 0)
            {
                RemoveOneByte(src);
                return false;
            }

            int dataStart = at2 + 1;

            long normalDataLength64 =
                AR_HEADER_SIZE +
                (long)frameCount * sizeof(double) * AR_NORMAL_DATA_COUNT;

            long pommDataLength64 =
                AR_HEADER_SIZE +
                (long)frameCount * sizeof(double) * AR_POMM_DATA_COUNT;

            if (normalDataLength64 > int.MaxValue ||
                pommDataLength64 > int.MaxValue)
            {
                RemoveOneByte(src);
                return false;
            }

            int normalTail = dataStart + (int)normalDataLength64;
            int pommTail = dataStart + (int)pommDataLength64;

            // Normal 9 arrays
            if (src.Count >= normalTail + 3 && IsTail(src, normalTail))
            {
                frame = Take(src, normalTail + 3);
                return true;
            }

            // Pseudo OMM 17 arrays
            if (src.Count >= pommTail + 3)
            {
                if (IsTail(src, pommTail))
                {
                    frame = Take(src, pommTail + 3);
                    return true;
                }

                // 충분한 길이가 들어왔는데 9/17 어느 쪽도 아니면 sync 오류
                RemoveOneByte(src);
                return false;
            }

            return false;
        }

        private static bool IsTail(List<byte> src, int pos)
        {
            if (pos < 0 || src.Count < pos + 3)
                return false;

            return src[pos] == (byte)'@' &&
                   src[pos + 1] == 0x0D &&
                   src[pos + 2] == 0x0A;
        }

        private static int IndexOfCRLF(List<byte> src, int start)
        {
            for (int i = start; i < src.Count - 1; i++)
            {
                if (src[i] == 0x0D && src[i + 1] == 0x0A)
                    return i;
            }

            return -1;
        }

        private static int IndexOfByte(
            List<byte> src,
            byte value,
            int start,
            int endExclusive)
        {
            int end = Math.Min(endExclusive, src.Count);

            for (int i = start; i < end; i++)
            {
                if (src[i] == value)
                    return i;
            }

            return -1;
        }

        private static string GetAscii(List<byte> src, int start, int endExclusive)
        {
            int len = endExclusive - start;
            if (len <= 0)
                return string.Empty;

            return Encoding.ASCII.GetString(
                src.GetRange(start, len).ToArray());
        }

        private static byte[] Take(List<byte> src, int count)
        {
            byte[] result = src.GetRange(0, count).ToArray();
            src.RemoveRange(0, count);
            return result;
        }

        private static void RemoveOneByte(List<byte> src)
        {
            if (src != null && src.Count > 0)
                src.RemoveAt(0);
        }
    }

    #endregion

    public class Network : IDisposable
    {
        public event EventHandler<string> LogEmitted;

        public sealed class FrameReceivedEventArgs : EventArgs
        {
            public TcpClient Client { get; private set; }
            public byte[] Frame { get; private set; }

            public FrameReceivedEventArgs(TcpClient client, byte[] frame)
            {
                Client = client;
                Frame = frame;
            }
        }

        public event EventHandler<FrameReceivedEventArgs> FrameReceived;

        private TcpListener _listener;
        private readonly List<TcpClient> _clients = new List<TcpClient>();
        private readonly Dictionary<TcpClient, NetworkStream> _streams =
            new Dictionary<TcpClient, NetworkStream>();
        private readonly Dictionary<TcpClient, bool> _alive =
            new Dictionary<TcpClient, bool>();
        private readonly Dictionary<TcpClient, object> _sendLocks =
            new Dictionary<TcpClient, object>();
        private readonly object _lock = new object();

        private CancellationTokenSource _acceptCts;
        private Task _acceptTask;

        private readonly TimeSpan _readTimeout;
        private readonly IFrameParser _parser;

        public bool SingleClientMode { get; set; } = true;

        // Client의 기본 RX timeout(30 sec)보다 짧은 5 sec 주기로 PING을 보내
        // Idle 상태에서도 연결이 유지되도록 기본값을 true로 둔다.
        public bool EnableMonitorPing { get; set; } = true;

        public bool IsRunning
        {
            get { return _listener != null; }
        }

        public Network(int readTimeoutSeconds = 30, IFrameParser parser = null)
        {
            _readTimeout = TimeSpan.FromSeconds(Math.Max(1, readTimeoutSeconds));
            _parser = parser ?? new DefaultFrameParser();
        }

        public void StartServer(int port)
        {
            if (_listener != null)
                return;

            _listener = new TcpListener(IPAddress.Any, port);
            _listener.Start();

            _acceptCts = new CancellationTokenSource();
            _acceptTask = Task.Run(() => AcceptLoopAsync(_acceptCts.Token));

            Log(string.Format("[Server] Listen start on *:{0}", port));
        }

        public void StopServer()
        {
            try
            {
                if (_acceptCts != null)
                    _acceptCts.Cancel();

                // AcceptTcpClientAsync 자체는 CancellationToken을 받지 않으므로
                // Listener를 먼저 Stop해서 Accept 대기를 깨운다.
                if (_listener != null)
                {
                    try { _listener.Stop(); }
                    catch { }
                }

                try
                {
                    if (_acceptTask != null)
                        _acceptTask.Wait(1000);
                }
                catch
                {
                }

                List<TcpClient> snap;
                lock (_lock)
                {
                    snap = new List<TcpClient>(_clients);
                }

                foreach (TcpClient c in snap)
                    RemoveClient(c);

                _listener = null;

                if (_acceptCts != null)
                {
                    _acceptCts.Dispose();
                    _acceptCts = null;
                }

                _acceptTask = null;

                Log("[Server] Server stopped");
            }
            catch (Exception ex)
            {
                Log("[Server] Stop error: " + ex.Message);
            }
        }

        public void Dispose()
        {
            StopServer();
        }

        public List<TcpClient> GetConnectedClients()
        {
            lock (_lock)
            {
                return new List<TcpClient>(_clients);
            }
        }

        public bool IsClientAlive(TcpClient client)
        {
            lock (_lock)
            {
                bool alive;
                return _alive.TryGetValue(client, out alive) && alive;
            }
        }

        public void SendData(byte[] data)
        {
            BroadcastData(data);
        }

        public void SendDataToClient(TcpClient client, byte[] data)
        {
            if (client == null || data == null || data.Length == 0)
                return;

            NetworkStream ns;
            object sendLock;

            lock (_lock)
            {
                if (!_streams.TryGetValue(client, out ns))
                    return;

                if (!_sendLocks.TryGetValue(client, out sendLock))
                {
                    sendLock = new object();
                    _sendLocks[client] = sendLock;
                }
            }

            try
            {
                lock (sendLock)
                {
                    ns.Write(data, 0, data.Length);
                }
            }
            catch (Exception ex)
            {
                Log("[TX] Send error: " + ex.Message);
                RemoveClient(client);
            }
        }

        public void BroadcastData(byte[] data)
        {
            if (data == null || data.Length == 0)
                return;

            List<TcpClient> clients = GetConnectedClients();

            foreach (TcpClient client in clients)
                SendDataToClient(client, data);
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    TcpListener listener = _listener;
                    if (listener == null)
                        break;

                    TcpClient client =
                        await listener.AcceptTcpClientAsync().ConfigureAwait(false);

                    client.NoDelay = true;
                    NetworkStream stream = client.GetStream();

                    if (SingleClientMode)
                    {
                        List<TcpClient> oldClients = GetConnectedClients();
                        foreach (TcpClient old in oldClients)
                            RemoveClient(old);
                    }

                    lock (_lock)
                    {
                        _clients.Add(client);
                        _streams[client] = stream;
                        _alive[client] = true;
                        _sendLocks[client] = new object();
                    }

                    Log("[ACCEPT] " + SafeEP(client));

                    // 개별 client loop는 Accept loop와 분리해서 실행한다.
                    Task ignored = HandleClientAsync(client, stream, ct);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    if (ct.IsCancellationRequested || _listener == null)
                        break;

                    Log("[ACCEPT] Socket error");
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested)
                        break;

                    Log("[ACCEPT] Error: " + ex.Message);

                    try
                    {
                        await Task.Delay(200, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        break;
                    }
                }
            }

            Log("[Server] Accept loop end");
        }

        private async Task HandleClientAsync(
            TcpClient client,
            NetworkStream stream,
            CancellationToken outerCt)
        {
            List<byte> ring = new List<byte>(64 * 1024);
            byte[] buffer = new byte[8192];

            if (EnableMonitorPing)
            {
                Task ignored = MonitorPingAsync(client, stream, outerCt);
            }

            try
            {
                while (!outerCt.IsCancellationRequested)
                {
                    int read;

                    using (CancellationTokenSource timeoutCts =
                        new CancellationTokenSource(_readTimeout))
                    using (CancellationTokenSource linked =
                        CancellationTokenSource.CreateLinkedTokenSource(
                            timeoutCts.Token,
                            outerCt))
                    {
                        try
                        {
                            read = await stream.ReadAsync(
                                    buffer,
                                    0,
                                    buffer.Length,
                                    linked.Token)
                                .ConfigureAwait(false);

                            if (read == 0)
                                break;
                        }
                        catch (OperationCanceledException)
                        {
                            if (!outerCt.IsCancellationRequested)
                                Log("[RX] timeout -> disconnect");

                            break;
                        }
                    }

                    for (int i = 0; i < read; i++)
                        ring.Add(buffer[i]);

                    SetAlive(client, true);

                    int guard = 0;

                    while (true)
                    {
                        byte[] frame;
                        bool extracted = _parser.TryExtract(ring, out frame);

                        if (!extracted)
                            break;

                        if (frame != null && frame.Length > 0)
                        {
                            try
                            {
                                EventHandler<FrameReceivedEventArgs> handler =
                                    FrameReceived;

                                if (handler != null)
                                {
                                    handler(
                                        this,
                                        new FrameReceivedEventArgs(client, frame));
                                }
                            }
                            catch (Exception ex)
                            {
                                Log("[RX] Event error: " + ex.Message);
                            }
                        }

                        guard++;
                        if (guard > 1000)
                        {
                            Log("[RX] parser guard break");
                            break;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (!outerCt.IsCancellationRequested)
                    Log("[RX] Exception: " + ex.Message);
            }
            finally
            {
                RemoveClient(client);
                Log("[DISCONNECT] " + SafeEP(client));
            }
        }

        private async Task MonitorPingAsync(
            TcpClient client,
            NetworkStream stream,
            CancellationToken ct)
        {
            byte[] ping = Encoding.ASCII.GetBytes("PING\r\n");

            object sendLock;
            lock (_lock)
            {
                if (!_sendLocks.TryGetValue(client, out sendLock))
                {
                    sendLock = new object();
                    _sendLocks[client] = sendLock;
                }
            }

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(5000, ct).ConfigureAwait(false);

                    lock (sendLock)
                    {
                        stream.Write(ping, 0, ping.Length);
                    }

                    bool disconnected =
                        client.Client.Poll(0, SelectMode.SelectRead) &&
                        client.Client.Available == 0;

                    SetAlive(client, !disconnected);

                    if (disconnected)
                        break;
                }
                catch
                {
                    break;
                }
            }
        }

        private void SetAlive(TcpClient client, bool alive)
        {
            lock (_lock)
            {
                if (_alive.ContainsKey(client))
                    _alive[client] = alive;
            }
        }

        private void RemoveClient(TcpClient client)
        {
            if (client == null)
                return;

            NetworkStream stream = null;

            lock (_lock)
            {
                _clients.Remove(client);

                if (_streams.TryGetValue(client, out stream))
                    _streams.Remove(client);

                _alive.Remove(client);
                _sendLocks.Remove(client);
            }

            try
            {
                if (stream != null)
                    stream.Close();
            }
            catch
            {
            }

            try
            {
                client.Close();
            }
            catch
            {
            }
        }

        private static string SafeEP(TcpClient client)
        {
            try
            {
                if (client == null || client.Client == null ||
                    client.Client.RemoteEndPoint == null)
                    return "(null)";

                return client.Client.RemoteEndPoint.ToString();
            }
            catch
            {
                return "(unknown)";
            }
        }

        private void Log(string message)
        {
            EventHandler<string> handler = LogEmitted;

            if (handler != null)
            {
                handler(
                    this,
                    message.EndsWith("\r\n")
                        ? message
                        : message + "\r\n");
            }
        }

        public void SendLineToClient(TcpClient client, string line)
        {
            string text = line ?? string.Empty;

            if (!text.EndsWith("\r\n"))
                text += "\r\n";

            SendDataToClient(
                client,
                Encoding.ASCII.GetBytes(text));
        }

        public void SendTokensToClient(
            TcpClient client,
            string cmd,
            params string[] args)
        {
            StringBuilder sb = new StringBuilder(cmd ?? string.Empty);

            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    sb.Append('@')
                      .Append(args[i] ?? string.Empty);
                }
            }

            sb.Append("\r\n");

            SendDataToClient(
                client,
                Encoding.ASCII.GetBytes(sb.ToString()));
        }
    }
}
