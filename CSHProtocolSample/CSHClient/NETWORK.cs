using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CSHClient
{
    // ================================================================
    // C# 7.3 호환 클라이언트 네트워크 코어
    //
    // - TCP/IP Client
    // - 자동 재연결
    // - Binary Packet 지원
    //
    // Protocol
    //
    // ASCII
    //   CMD@...\r\n
    //
    // A_D
    //   A_D@<count>@<Binary>@\r\n
    //
    // A_R
    //   A_R@<frameCount>@<Binary>@\r\n
    //
    // A_R Binary
    //   Header : 44 Byte
    //
    //   Normal:
    //      9 * frameCount * sizeof(double)
    //
    //   Pseudo OMM:
    //      17 * frameCount * sizeof(double)
    //
    // ================================================================


    #region Frame Parser

    public interface IFrameParser
    {
        bool TryExtract(List<byte> src, out byte[] frame);
    }


    public sealed class DefaultFrameParser : IFrameParser
    {
        private const int AR_HEADER_SIZE = 44;

        private const int AR_NORMAL_DATA_COUNT = 9;
        private const int AR_POMM_DATA_COUNT = 17;
        
        private const int AO_DATA_SIZE = 104;

        public bool TryExtract(List<byte> src, out byte[] frame)
        {
            frame = null;

            if (src == null || src.Count == 0)
                return false;


            // ============================================================
            // 첫 번째 '@' 검색
            //
            // 여기서 CRLF를 먼저 찾으면 안 됨.
            //
            // A_R / A_D Binary Data 내부에 0D 0A가 존재할 수 있기 때문.
            // ============================================================

            int at1 = IndexOfByte(
                src,
                (byte)'@',
                0,
                src.Count);


            // 아직 Command 구분자가 안 들어온 경우
            if (at1 < 0)
            {
                // 일반 ASCII 패킷일 수도 있으므로 CRLF 확인
                int crlf = IndexOfCRLF(src, 0);

                if (crlf < 0)
                    return false;

                frame = Take(src, crlf + 2);

                return true;
            }


            // ============================================================
            // Command
            // ============================================================

            string cmd = GetAscii(src, 0, at1);


            // ============================================================
            // A_D Binary Packet
            // ============================================================

            if (cmd == "A_D")
            {
                return TryExtractAD(
                    src,
                    at1,
                    out frame);
            }


            // ============================================================
            // A_R Binary Packet
            // ============================================================

            if (cmd == "A_R")
            {
                return TryExtractAR(
                    src,
                    at1,
                    out frame);
            }

            // ============================================================
            // A_O Binary Packet
            // ============================================================

            if (cmd == "A_O")
            {
                return TryExtractAO(
                    src,
                    at1,
                    out frame);
            }

            // ============================================================
            // 기타 ASCII Packet
            // ============================================================

            int asciiCrlf = IndexOfCRLF(src, 0);

            if (asciiCrlf < 0)
                return false;

            frame = Take(
                src,
                asciiCrlf + 2);

            return true;
        }

        // ================================================================
        // A_O
        //
        // A_O@<104 Byte Binary>@\r\n
        // ================================================================

        private bool TryExtractAO(
            List<byte> src,
            int at1,
            out byte[] frame)
        {
            frame = null;

            int dataStart = at1 + 1;
            int tailPos = dataStart + AO_DATA_SIZE;

            // Binary 104 Byte + @\r\n까지 모두 들어올 때까지 대기
            if (src.Count < tailPos + 3)
                return false;

            if (!IsTail(src, tailPos))
            {
                RemoveOneByte(src);
                return false;
            }

            frame = Take(
                src,
                tailPos + 3);

            return true;
        }
        // ================================================================
        // A_D
        //
        // A_D@<count>@<double[count]>@\r\n
        // ================================================================

        private bool TryExtractAD(
            List<byte> src,
            int at1,
            out byte[] frame)
        {
            frame = null;


            int at2 = IndexOfByte(
                src,
                (byte)'@',
                at1 + 1,
                src.Count);

            if (at2 < 0)
                return false;


            string countStr =
                GetAscii(
                    src,
                    at1 + 1,
                    at2);


            int count;

            if (!int.TryParse(countStr, out count) ||
                count < 0)
            {
                // Packet Sync가 깨졌다고 판단
                RemoveOneByte(src);

                return false;
            }


            int dataStart = at2 + 1;

            int dataLength =
                count * sizeof(double);


            int tailPos =
                dataStart + dataLength;


            // Binary + @\r\n까지 전부 들어올 때까지 대기
            if (src.Count < tailPos + 3)
                return false;


            if (!IsTail(src, tailPos))
            {
                RemoveOneByte(src);

                return false;
            }


            frame =
                Take(
                    src,
                    tailPos + 3);

            return true;
        }


        // ================================================================
        // A_R
        //
        // A_R@<frameCount>@<Binary>@\r\n
        //
        // Binary Header
        //
        // Int64   Time          8
        // Int32   FrameCount    4
        // Double  FPS           8
        // Double  LED Left      8
        // Double  LED Right     8
        // Double  Test Time     8
        //
        // Total = 44 Byte
        //
        //
        // Normal
        //
        //   9 arrays
        //
        // Pseudo OMM
        //
        //   17 arrays
        //
        // ================================================================

        private bool TryExtractAR(
            List<byte> src,
            int at1,
            out byte[] frame)
        {
            frame = null;


            // ------------------------------------------------------------
            // 두 번째 '@'
            //
            // A_R@1000@
            //           ^
            // ------------------------------------------------------------

            int at2 = IndexOfByte(
                src,
                (byte)'@',
                at1 + 1,
                src.Count);

            if (at2 < 0)
                return false;


            string frameCountStr =
                GetAscii(
                    src,
                    at1 + 1,
                    at2);


            int frameCount;

            if (!int.TryParse(
                    frameCountStr,
                    out frameCount) ||
                frameCount <= 0)
            {
                RemoveOneByte(src);

                return false;
            }


            int dataStart =
                at2 + 1;


            // ============================================================
            // Normal A_R
            //
            // 44 + frameCount * 8 * 9
            // ============================================================

            long normalDataLength64 =
                AR_HEADER_SIZE +
                (long)frameCount *
                sizeof(double) *
                AR_NORMAL_DATA_COUNT;


            // ============================================================
            // Pseudo OMM A_R
            //
            // 44 + frameCount * 8 * 17
            // ============================================================

            long pommDataLength64 =
                AR_HEADER_SIZE +
                (long)frameCount *
                sizeof(double) *
                AR_POMM_DATA_COUNT;


            // 비정상적으로 큰 값 방어
            if (normalDataLength64 > int.MaxValue ||
                pommDataLength64 > int.MaxValue)
            {
                RemoveOneByte(src);

                return false;
            }


            int normalDataLength =
                (int)normalDataLength64;

            int pommDataLength =
                (int)pommDataLength64;


            int normalTail =
                dataStart +
                normalDataLength;

            int pommTail =
                dataStart +
                pommDataLength;


            // ============================================================
            // 1. Normal 9 Data 확인
            //
            // A_R packet이 9-array이면
            // 이 위치에 정확히 @\r\n이 존재함.
            // ============================================================

            if (src.Count >= normalTail + 3)
            {
                if (IsTail(src, normalTail))
                {
                    frame =
                        Take(
                            src,
                            normalTail + 3);

                    return true;
                }
            }


            // ============================================================
            // 2. Pseudo OMM 17 Data 확인
            // ============================================================

            if (src.Count >= pommTail + 3)
            {
                if (IsTail(src, pommTail))
                {
                    frame =
                        Take(
                            src,
                            pommTail + 3);

                    return true;
                }


                // 여기까지 데이터가 충분히 들어왔는데
                // 9도 아니고 17도 아니면 Packet Sync 오류
                RemoveOneByte(src);

                return false;
            }


            // ============================================================
            // 아직 전체 데이터가 안 들어옴
            //
            // TCP는 여러 번 나눠서 받을 수 있으므로
            // 여기서는 데이터 삭제하지 않고 기다림.
            // ============================================================

            return false;
        }


        // ================================================================
        // Tail 확인
        //
        // @\r\n
        // ================================================================

        private static bool IsTail(
            List<byte> src,
            int pos)
        {
            if (pos < 0)
                return false;

            if (src.Count < pos + 3)
                return false;


            return
                src[pos] == (byte)'@' &&
                src[pos + 1] == 0x0D &&
                src[pos + 2] == 0x0A;
        }


        // ================================================================
        // CRLF 검색
        // ================================================================

        private static int IndexOfCRLF(
            List<byte> src,
            int start)
        {
            for (int i = start;
                 i < src.Count - 1;
                 i++)
            {
                if (src[i] == 0x0D &&
                    src[i + 1] == 0x0A)
                {
                    return i;
                }
            }

            return -1;
        }


        // ================================================================
        // Byte 검색
        // ================================================================

        private static int IndexOfByte(
            List<byte> src,
            byte value,
            int start,
            int endExclusive)
        {
            int end =
                Math.Min(
                    endExclusive,
                    src.Count);


            for (int i = start;
                 i < end;
                 i++)
            {
                if (src[i] == value)
                    return i;
            }

            return -1;
        }


        // ================================================================
        // ASCII 변환
        // ================================================================

        private static string GetAscii(
            List<byte> src,
            int start,
            int endExclusive)
        {
            int len =
                endExclusive - start;


            if (len <= 0)
                return string.Empty;


            return Encoding.ASCII.GetString(
                src.GetRange(
                    start,
                    len)
                .ToArray());
        }


        // ================================================================
        // Buffer 앞부분 가져오고 제거
        // ================================================================

        private static byte[] Take(
            List<byte> src,
            int count)
        {
            byte[] result =
                src.GetRange(
                    0,
                    count)
                .ToArray();


            src.RemoveRange(
                0,
                count);


            return result;
        }


        // ================================================================
        // Sync 오류 발생 시 한 Byte 제거
        // ================================================================

        private static void RemoveOneByte(
            List<byte> src)
        {
            if (src != null &&
                src.Count > 0)
            {
                src.RemoveAt(0);
            }
        }
    }

    #endregion


    // ====================================================================
    //
    // Network Client
    //
    // ====================================================================

    public class NetworkClient : IDisposable
    {
        // ================================================================
        // Event
        // ================================================================

        public event EventHandler<string> LogEvented;

        public event EventHandler<byte[]> RecieveEvened;


        // ================================================================
        // TCP
        // ================================================================

        private TcpClient _client;

        private NetworkStream _stream;


        private readonly object _sendLock =
            new object();


        // ================================================================
        // Runner
        // ================================================================

        private CancellationTokenSource _runnerCts;

        private Task _runnerTask;

        private Task _readTask;


        // ================================================================
        // Parser
        // ================================================================

        private readonly IFrameParser _parser;


        // ================================================================
        // Read Timeout
        // ================================================================

        private readonly TimeSpan _readTimeout;


        // ================================================================
        // Connection
        // ================================================================

        private volatile bool _isConnected;


        public bool IsConnected
        {
            get
            {
                return _isConnected;
            }
        }


        // ================================================================
        // Constructor
        // ================================================================

        public NetworkClient(
            int readTimeoutSeconds = 30,
            IFrameParser parser = null)
        {
            _readTimeout =
                TimeSpan.FromSeconds(
                    Math.Max(
                        1,
                        readTimeoutSeconds));


            _parser =
                parser ??
                new DefaultFrameParser();
        }


        // ================================================================
        // Start
        // ================================================================

        public async Task StartClientAsync(
            string host,
            int port)
        {
            if (_runnerTask != null)
                return;


            _runnerCts =
                new CancellationTokenSource();


            CancellationToken ct =
                _runnerCts.Token;


            _runnerTask =
                Task.Run(
                    async () =>
                    {
                        int backoffMs = 500;


                        while (!ct.IsCancellationRequested)
                        {
                            try
                            {
                                OnLog(
                                    string.Format(
                                        "[Client] Connecting to {0}:{1}...",
                                        host,
                                        port));


                                TcpClient cli =
                                    new TcpClient();


                                await cli
                                    .ConnectAsync(
                                        host,
                                        port)
                                    .ConfigureAwait(false);


                                cli.NoDelay = true;


                                lock (_sendLock)
                                {
                                    _client = cli;

                                    _stream =
                                        cli.GetStream();
                                }


                                _isConnected = true;


                                // 연결 성공하면 재연결 Delay 초기화
                                backoffMs = 500;


                                OnLog(
                                    "[Client] Connected\r\n");


                                // ========================================
                                // Receive Thread
                                // ========================================

                                _readTask =
                                    Task.Run(
                                        () =>
                                            ReadLoopAsync(ct));


                                await _readTask
                                    .ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                break;
                            }
                            catch (Exception ex)
                            {
                                OnLog(
                                    "[Client] Connect/Read error: " +
                                    ex.Message +
                                    "\r\n");
                            }
                            finally
                            {
                                _isConnected = false;


                                lock (_sendLock)
                                {
                                    try
                                    {
                                        if (_stream != null)
                                            _stream.Close();
                                    }
                                    catch
                                    {
                                    }


                                    try
                                    {
                                        if (_client != null)
                                            _client.Close();
                                    }
                                    catch
                                    {
                                    }


                                    _stream = null;

                                    _client = null;
                                }
                            }


                            // ============================================
                            // Reconnect Delay
                            // ============================================

                            if (ct.IsCancellationRequested)
                                break;


                            await Task
                                .Delay(
                                    backoffMs,
                                    ct)
                                .ConfigureAwait(false);


                            backoffMs =
                                Math.Min(
                                    backoffMs * 2,
                                    5000);
                        }

                    },
                    ct);


            await Task.Yield();
        }


        // ================================================================
        // Stop
        // ================================================================

        public async Task StopClientAsync()
        {
            try
            {
                if (_runnerCts != null)
                {
                    _runnerCts.Cancel();
                }


                if (_runnerTask != null)
                {
                    try
                    {
                        await _runnerTask
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                    }


                    _runnerTask = null;
                }
            }
            finally
            {
                lock (_sendLock)
                {
                    try
                    {
                        if (_stream != null)
                            _stream.Close();
                    }
                    catch
                    {
                    }


                    try
                    {
                        if (_client != null)
                            _client.Close();
                    }
                    catch
                    {
                    }


                    _stream = null;

                    _client = null;

                    _isConnected = false;
                }
            }
        }


        // ================================================================
        // Send Command
        //
        // 예:
        //
        // P_S@\r\n
        //
        // ================================================================

        public Task SendCmdAsync(
            string cmd)
        {
            if (cmd == null)
                cmd = string.Empty;


            if (!cmd.EndsWith("@"))
                cmd += "@";


            if (!cmd.EndsWith("\r\n"))
                cmd += "\r\n";


            byte[] data =
                Encoding.ASCII.GetBytes(cmd);


            return SendRawAsync(data);
        }


        // ================================================================
        // Send ASCII
        //
        // 예:
        //
        // R_S@1000\r\n
        //
        // ================================================================

        public Task SendAsciiAsync(
            string cmd,
            params string[] args)
        {
            StringBuilder sb =
                new StringBuilder(
                    cmd ?? string.Empty);


            if (args != null)
            {
                for (int i = 0;
                     i < args.Length;
                     i++)
                {
                    sb
                        .Append('@')
                        .Append(
                            args[i] ??
                            string.Empty);
                }
            }


            sb.Append("\r\n");


            byte[] data =
                Encoding.ASCII.GetBytes(
                    sb.ToString());


            return SendRawAsync(data);
        }


        // ================================================================
        // Send Raw
        // ================================================================

        public Task SendRawAsync(
            byte[] data)
        {
            try
            {
                if (data == null ||
                    data.Length == 0)
                {
                    return Task.CompletedTask;
                }


                lock (_sendLock)
                {
                    if (_stream == null ||
                        !_isConnected)
                    {
                        throw new InvalidOperationException(
                            "Not connected");
                    }


                    _stream.Write(
                        data,
                        0,
                        data.Length);
                }


                return Task.CompletedTask;
            }
            catch (Exception ex)
            {
                OnLog(
                    "[TX] Send error: " +
                    ex.Message +
                    "\r\n");


                return Task.FromException(ex);
            }
        }


        // ================================================================
        // Receive Loop
        // ================================================================

        private async Task ReadLoopAsync(
            CancellationToken ct)
        {
            // A_R 10000 frame / 17 data면
            // 약 1.36 MB 정도이므로 List가 자동 확장됨.
            //
            // 초기 capacity는 64 KB로 충분.
            List<byte> ring =
                new List<byte>(
                    64 * 1024);


            byte[] buf =
                new byte[8192];


            try
            {
                while (!ct.IsCancellationRequested)
                {
                    int read;


                    // ================================================
                    // Stream Snapshot
                    // ================================================

                    NetworkStream localStream;


                    lock (_sendLock)
                    {
                        if (_stream == null)
                            break;


                        localStream = _stream;
                    }


                    // ================================================
                    // TCP Receive
                    // ================================================

                    using (
                        CancellationTokenSource timeoutCts =
                            new CancellationTokenSource(
                                _readTimeout))
                    using (
                        CancellationTokenSource linked =
                            CancellationTokenSource
                                .CreateLinkedTokenSource(
                                    timeoutCts.Token,
                                    ct))
                    {
                        try
                        {
                            read =
                                await localStream
                                    .ReadAsync(
                                        buf,
                                        0,
                                        buf.Length,
                                        linked.Token)
                                    .ConfigureAwait(false);


                            if (read == 0)
                                break;
                        }
                        catch (OperationCanceledException)
                        {
                            if (!ct.IsCancellationRequested)
                            {
                                OnLog(
                                    "[RX] timeout -> reconnect\r\n");
                            }

                            break;
                        }
                    }


                    // ================================================
                    // Ring Buffer에 추가
                    // ================================================

                    for (int i = 0;
                         i < read;
                         i++)
                    {
                        ring.Add(buf[i]);
                    }


                    // ================================================
                    // 완성된 Packet 추출
                    // ================================================

                    int guard = 0;


                    while (true)
                    {
                        byte[] frame;


                        bool extracted =
                            _parser.TryExtract(
                                ring,
                                out frame);


                        if (!extracted)
                            break;


                        if (frame != null &&
                            frame.Length > 0)
                        {
                            try
                            {
                                EventHandler<byte[]> h =
                                    RecieveEvened;


                                if (h != null)
                                    h(this, frame);
                            }
                            catch (Exception ex)
                            {
                                OnLog(
                                    "[RX] Event error: " +
                                    ex.Message +
                                    "\r\n");
                            }
                        }


                        guard++;


                        if (guard > 1000)
                        {
                            OnLog(
                                "[RX] parser guard break\r\n");

                            break;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                OnLog(
                    "[RX] Exception: " +
                    ex.Message +
                    "\r\n");
            }
        }


        // ================================================================
        // Log
        // ================================================================

        private void OnLog(
            string message)
        {
            EventHandler<string> h =
                LogEvented;


            if (h != null)
                h(this, message);
        }


        // ================================================================
        // Dispose
        // ================================================================

        public void Dispose()
        {
            try
            {
                StopClientAsync()
                    .GetAwaiter()
                    .GetResult();
            }
            catch
            {
            }
        }
    }
}