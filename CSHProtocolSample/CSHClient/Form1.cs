using CSHClient; // Make sure this namespace contains NetworkClient with reconnect runner
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Windows.Forms;

namespace CSHClient
{
    public partial class Form1 : Form
    {
        private NetworkClient _client = null;
        private System.Windows.Forms.Timer _lampTimer;
        private const int MaxLogChars = 200_000;

        public Form1()
        {
            InitializeComponent();

            // Default text if blanks
            if (string.IsNullOrWhiteSpace(txtHost.Text)) txtHost.Text = "127.0.0.1";
            if (string.IsNullOrWhiteSpace(txtPort.Text)) txtPort.Text = "5000";

            InitLamp(); // network status indicator timer
        }

        /// <summary>
        /// UI helper to marshal calls to UI thread safely.
        /// </summary>
        private void UI(Action a)
        {
            if (InvokeRequired) BeginInvoke(a);
            else a();
        }

        /// <summary>
        /// Append a line to log textbox with timestamp and auto-scroll.
        /// </summary>
        public void AddViewLog(string lstr, bool showTime = true)
        {
            Action write = () =>
            {
                if (txtLog.TextLength > MaxLogChars) txtLog.Clear();
                if (showTime)
                {
                    var ts = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
                    txtLog.AppendText($"{ts}, {lstr}");
                }
                else
                {
                    txtLog.AppendText(lstr);
                }
                txtLog.SelectionStart = txtLog.TextLength;
                txtLog.ScrollToCaret();
            };

            if (InvokeRequired) BeginInvoke((MethodInvoker)(() => write()));
            else write();
        }

        /// <summary>
        /// Simple status lamp that shows connection state (Blue=Connected, Red=Disconnected).
        /// </summary>
        private void InitLamp()
        {
            _lampTimer = new System.Windows.Forms.Timer();
            _lampTimer.Interval = 500;
            _lampTimer.Tick += (s, e) =>
            {
                if (IsDisposed || !IsHandleCreated) return;
                bool connected = (_client != null && _client.IsConnected);
                lblNetwork.BackColor = connected ? System.Drawing.Color.Blue : System.Drawing.Color.Red;
            };
            _lampTimer.Start();
        }

        /// <summary>
        /// Start the reconnecting client once the form is loaded.
        /// </summary>
        protected override async void OnLoad(EventArgs e)
        {
            base.OnLoad(e);

            _client = new NetworkClient();
            _client.LogEvented += (s, msg) => UI(() => AddViewLog(msg + (msg.EndsWith("\r\n") ? "" : "\r\n")));
            _client.RecieveEvened += Client_RecieveEvened;

            int port;
            if (!int.TryParse(txtPort.Text, out port)) port = 5000;

            try
            {
                // Reconnecting runner starts inside StartClientAsync (from the version I provided)
                await _client.StartClientAsync(txtHost.Text.Trim(), port);
            }
            catch (Exception ex)
            {
                AddViewLog("[ERR] Connect start: " + ex.Message + "\r\n");
            }
        }

        /// <summary>
        /// Stop runner/timer cleanly on closing.
        /// </summary>
        protected override async void OnFormClosing(FormClosingEventArgs e)
        {
            base.OnFormClosing(e);
            try
            {
                if (_lampTimer != null)
                {
                    _lampTimer.Stop();
                    _lampTimer.Dispose();
                    _lampTimer = null;
                }

                if (_client != null)
                {
                    await _client.StopClientAsync();
                    _client = null;
                }
            }
            catch { }
        }

        /// <summary>
        /// Handle one complete frame (frame already includes trailing "@\r\n").
        /// Matches server protocol:
        ///   - A_D@<count>@<payload>@\r\n   (payload = count * double, LE)
        ///   - A_R@<framCnt>@<payload>@\r\n (payload = 44B header + 6 arrays * framCnt, LE)
        ///   - A_M@<id>@\r\n                (ASCII only)
        /// </summary>
        /// 
        private bool _oisOption = true;
        private void Client_RecieveEvened(object sender, byte[] frame)
        {
            // 파싱/문자열 생성은 수신 스레드에서 수행하고, 화면 출력만 AddViewLog가 UI 스레드로 넘김
            // (전체 파싱을 UI 스레드에서 돌리면 대용량 A_R 수신 시 UI 락 발생)
            Action parse = () => {
                // Find CRLF once (for fallback ASCII dump)
                int crlf = -1;
                for (int i = 0; i < frame.Length - 1; i++)
                {
                    if (frame[i] == 0x0D && frame[i + 1] == 0x0A) { crlf = i; break; }
                }

                // First '@' separates CMD from the rest
                int firstAt = Array.IndexOf(frame, (byte)'@');
                if (firstAt <= 0)
                {
                    if (crlf >= 0)
                    {
                        string sline = Encoding.ASCII.GetString(frame, 0, crlf);
                        AddViewLog("RX: " + sline + "\r\n");
                    }
                    else
                    {
                        AddViewLog("[WARN] Invalid frame (no '@' after CMD)\r\n");
                    }
                    return;
                }

                string cmd = Encoding.ASCII.GetString(frame, 0, firstAt);
                // ----------------- A_S -----------------
                if (cmd == "A_S") { AddViewLog("A_S Receive - Start Ready\r\n"); return; }
                // ----------------- A_D -----------------
                if (cmd == "A_D")
                {
                    int secondAt = Array.IndexOf(frame, (byte)'@', firstAt + 1);
                    if (secondAt < 0) { AddViewLog("[WARN] A_D header incomplete\r\n"); return; }

                    // <count>
                    string sCount = Encoding.ASCII.GetString(frame, firstAt + 1, secondAt - (firstAt + 1));
                    if (!int.TryParse(sCount, out int count) || count < 0)
                    {
                        AddViewLog("[WARN] A_D count parse fail\r\n");
                        return;
                    }

                    // Tail '@' is the char right before CRLF
                    int tailIdx = frame.Length - 3;
                    if (tailIdx < 0 || frame[tailIdx] != (byte)'@' || frame[tailIdx + 1] != 0x0D || frame[tailIdx + 2] != 0x0A)
                    {
                        AddViewLog("[WARN] A_D tail invalid\r\n");
                        return;
                    }

                    int dataStart = secondAt + 1;
                    int payloadLen = tailIdx - dataStart;
                    if (payloadLen <= 0) { AddViewLog("[WARN] A_D empty payload\r\n"); return; }

                    var payload = new byte[payloadLen];
                    Buffer.BlockCopy(frame, dataStart, payload, 0, payloadLen);

                    if (payloadLen % 8 != 0)
                        AddViewLog($"[WARN] A_D payload size({payloadLen}) not multiple of 8\r\n");

                    int actual = payloadLen / 8;
                    if (actual != count)
                        AddViewLog($"[WARN] A_D count mismatch header({count}) != actual({actual})\r\n");

                    var values = new double[actual];
                    for (int i = 0; i < actual; i++)
                        values[i] = BitConverter.ToDouble(payload, i * 8); // LE

                    AddViewLog($"A_D Receive (count={count}, doubles={actual})\r\n");
                    if (actual == 6)
                    {
                        AddViewLog($"  X={values[0]:0.000}, Y={values[1]:0.000}, Z={values[2]:0.000}, " + $"TX={values[3]:0.000}, TY={values[4]:0.000}, TZ={values[5]:0.000}\r\n");
                    }
                    else
                    {
                        var sb = new StringBuilder(actual * 20);
                        for (int i = 0; i < actual; i++)
                            sb.Append($"  [{i}] {values[i]:0.000}\r\n");
                        AddViewLog(sb.ToString(), false);
                    }
                    return;
                }

                // ----------------- A_R -----------------
                if (cmd == "A_R")
                {
                    int secondAt = Array.IndexOf(frame, (byte)'@', firstAt + 1);
                    if (secondAt < 0)
                    {
                        AddViewLog("[WARN] A_R header incomplete\r\n");
                        return;
                    }

                    // ASCII Header의 Frame Count
                    string cntStr = Encoding.ASCII.GetString(frame, firstAt + 1, secondAt - (firstAt + 1));

                    int frmCnt;
                    if (!int.TryParse(cntStr, out frmCnt) || frmCnt <= 0)
                    {
                        AddViewLog("[WARN] A_R framCnt parse fail\r\n");
                        return;
                    }

                    // 마지막 구조는 @\r\n
                    int tailIdx = frame.Length - 3;

                    if (tailIdx < 0 || frame[tailIdx] != (byte)'@' || frame[tailIdx + 1] != 0x0D || frame[tailIdx + 2] != 0x0A)
                    {
                        AddViewLog("[WARN] A_R tail invalid\r\n");
                        return;
                    }

                    int dataStart = secondAt + 1;
                    int payloadLen = tailIdx - dataStart;

                    const int HEADER_SIZE = 44;

                    if (payloadLen < HEADER_SIZE)
                    {
                        AddViewLog($"[WARN] A_R payload too small ({payloadLen})\r\n");
                        return;
                    }

                    // Binary Payload 복사
                    byte[] p = new byte[payloadLen];
                    Buffer.BlockCopy(frame, dataStart, p, 0, payloadLen);

                    int off = 0;

                    // ============================================================
                    // 44 Byte Header
                    // ============================================================

                    long sTime = ReadInt64LE(p, ref off);
                    int frameCt = ReadInt32LE(p, ref off);
                    double fps = ReadDoubleLE(p, ref off);
                    double ledL = ReadDoubleLE(p, ref off);
                    double ledR = ReadDoubleLE(p, ref off);
                    double testTime = ReadDoubleLE(p, ref off);

                    if (frameCt != frmCnt)
                    {
                        AddViewLog($"[WARN] A_R frameCount mismatch " + $"header({frmCnt}) != payload({frameCt})\r\n");
                    }

                    // ============================================================
                    // 데이터 배열 개수 계산
                    //
                    // Normal     : 9
                    // Pseudo OMM : 17
                    // ============================================================

                    int arrayDataBytes = payloadLen - HEADER_SIZE;
                    int oneArrayBytes = frmCnt * sizeof(double);

                    if (oneArrayBytes <= 0 || arrayDataBytes % oneArrayBytes != 0)
                    {
                        AddViewLog($"[WARN] A_R payload size invalid. " + $"Payload={payloadLen}, Frame={frmCnt}\r\n");
                        return;
                    }

                    int arrayCount = arrayDataBytes / oneArrayBytes;

                    if (arrayCount != 9 && arrayCount != 17)
                    {
                        AddViewLog($"[WARN] A_R unknown data count = {arrayCount}\r\n");
                        return;
                    }

                    bool pseudoOMM = (arrayCount == 17);

                    // ============================================================
                    // Array Reader
                    // ============================================================

                    double[] ReadArray(int count)
                    {
                        double[] arr = new double[count];

                        for (int i = 0; i < count; i++)
                            arr[i] = ReadDoubleLE(p, ref off);

                        return arr;
                    }

                    // ============================================================
                    // 공통 X,Y,Z
                    // ============================================================

                    double[] X = ReadArray(frmCnt);
                    double[] Y = ReadArray(frmCnt);
                    double[] Z = ReadArray(frmCnt);

                    double[] TX;
                    double[] TY;
                    double[] TZ;

                    double[] CoX;
                    double[] CoY;
                    double[] CoZ;

                    // ============================================================
                    // OIS Option에 따라 순서가 다름
                    // ============================================================

                    if (_oisOption)
                    {
                        // Server:
                        //
                        // X,Y,Z,
                        // COMP_TX,COMP_TY,COMP_TZ,
                        // TX,TY,TZ

                        CoX = ReadArray(frmCnt);
                        CoY = ReadArray(frmCnt);
                        CoZ = ReadArray(frmCnt);

                        TX = ReadArray(frmCnt);
                        TY = ReadArray(frmCnt);
                        TZ = ReadArray(frmCnt);
                    }
                    else
                    {
                        // Server:
                        //
                        // X,Y,Z,
                        // TX,TY,TZ,
                        // COMP_TX,COMP_TY,COMP_TZ

                        TX = ReadArray(frmCnt);
                        TY = ReadArray(frmCnt);
                        TZ = ReadArray(frmCnt);

                        CoX = ReadArray(frmCnt);
                        CoY = ReadArray(frmCnt);
                        CoZ = ReadArray(frmCnt);
                    }

                    // ============================================================
                    // Pseudo OMM
                    // ============================================================

                    double[] OmmX = null;
                    double[] OmmY = null;
                    double[] OmmZ = null;
                    double[] OmmTZ = null;

                    double[] OmmrX = null;
                    double[] OmmrY = null;
                    double[] OmmrZ = null;
                    double[] OmmrTZ = null;

                    if (pseudoOMM)
                    {
                        OmmX = ReadArray(frmCnt);
                        OmmY = ReadArray(frmCnt);
                        OmmZ = ReadArray(frmCnt);
                        OmmTZ = ReadArray(frmCnt);

                        OmmrX = ReadArray(frmCnt);
                        OmmrY = ReadArray(frmCnt);
                        OmmrZ = ReadArray(frmCnt);
                        OmmrTZ = ReadArray(frmCnt);
                    }

                    // ============================================================
                    // 최종 Size 확인
                    // ============================================================

                    if (off != payloadLen)
                    {
                        AddViewLog($"[WARN] A_R payload parsing mismatch. " + $"Read={off}, Total={payloadLen}\r\n");
                    }

                    // Unix Time -> DateTime
                    DateTimeOffset dto = DateTimeOffset.FromUnixTimeSeconds(sTime);

                    DateTime triggerTime = dto.LocalDateTime;

                    // ============================================================
                    // Header Log
                    // ============================================================

                    AddViewLog($"A_R Receive\r\n" + $"  Frame     = {frmCnt}\r\n" + $"  FPS       = {fps:0.00}\r\n" + $"  LED Left  = {ledL:0.00}\r\n" + $"  LED Right = {ledR:0.00}\r\n" + $"  Test Time = {testTime:0.000}\r\n" + $"  Data Cnt  = {arrayCount}\r\n" + $"  PseudoOMM = {pseudoOMM}\r\n" + $"  Trigger   = {triggerTime:yyyy-MM-dd HH:mm:ss}\r\n");

                    // ============================================================
                    // Frame Data
                    // ============================================================

                    // 전체 프레임을 StringBuilder로 모은 뒤 AppendText 1회로 출력 (대용량 수신 시 UI 락 방지)
                    var sb = new StringBuilder(frmCnt * (pseudoOMM ? 260 : 140));
                    for (int i = 0; i < frmCnt; i++)
                    {
                        if (pseudoOMM)
                        {
                            sb.Append($"[{i}] " + $"X={X[i]:0.00}, " + $"Y={Y[i]:0.00}, " + $"Z={Z[i]:0.00}, " + $"TX={TX[i]:0.00}, " + $"TY={TY[i]:0.00}, " + $"TZ={TZ[i]:0.00}, " + $"CoX={CoX[i]:0.00}, " + $"CoY={CoY[i]:0.00}, " + $"CoZ={CoZ[i]:0.00}, " + $"OmmX={OmmX[i]:0.00}, " + $"OmmY={OmmY[i]:0.00}, " + $"OmmZ={OmmZ[i]:0.00}, " + $"OmmTZ={OmmTZ[i]:0.00}, " + $"OmmrX={OmmrX[i]:0.00}, " + $"OmmrY={OmmrY[i]:0.00}, " + $"OmmrZ={OmmrZ[i]:0.00}, " + $"OmmrTZ={OmmrTZ[i]:0.00}\r\n");
                        }
                        else
                        {
                            sb.Append($"[{i}] " + $"X={X[i]:0.00}, " + $"Y={Y[i]:0.00}, " + $"Z={Z[i]:0.00}, " + $"TX={TX[i]:0.00}, " + $"TY={TY[i]:0.00}, " + $"TZ={TZ[i]:0.00}, " + $"CoX={CoX[i]:0.00}, " + $"CoY={CoY[i]:0.00}, " + $"CoZ={CoZ[i]:0.00}\r\n");
                        }
                    }
                    AddViewLog(sb.ToString(), false);

                    return;
                }

                // ----------------- A_M -----------------
                if (cmd == "A_M")
                {
                    int secondAt = Array.IndexOf(frame, (byte)'@', firstAt + 1);
                    if (secondAt < 0) { AddViewLog("[WARN] A_M missing 2nd '@'\r\n"); return; }

                    string markId = Encoding.ASCII.GetString(frame, firstAt + 1, secondAt - (firstAt + 1));
                    AddViewLog($"A_M Receive (Mark ID = {markId})\r\n");
                    return;
                }
                // ----------------- A_V -----------------
                if (cmd == "A_V")
                {
                    AddViewLog("A_V Receive - Image Save Complete\r\n");
                    return;
                }
                // ----------------- A_O ASCII Setting Option -----------------
                if (cmd == "A_O")
                {
                    int tailIdx = frame.Length - 3;
                    if (tailIdx <= firstAt + 1 || frame[tailIdx] != (byte)'@' || frame[tailIdx + 1] != 0x0D || frame[tailIdx + 2] != 0x0A)
                    {
                        AddViewLog("[WARN] A_O tail or payload invalid\r\n");
                        return;
                    }

                    int dataStart = firstAt + 1;
                    for (int i = dataStart; i < tailIdx; i++)
                    {
                        if (frame[i] >= 0x20 && frame[i] <= 0x7E) continue;
                        AddViewLog("[WARN] A_O payload must be ASCII text\r\n");
                        return;
                    }

                    Dictionary<string, string> options;
                    string error;
                    string payload = Encoding.ASCII.GetString(frame, dataStart, tailIdx - dataStart);
                    if (!TryParseSettingOptions(payload, out options, out error))
                    {
                        AddViewLog("[WARN] A_O " + error + "\r\n");
                        return;
                    }

                    StringBuilder log = new StringBuilder("A_O Receive - Setting Option (ASCII)\r\n");
                    foreach (string key in SettingOptionKeys) log.AppendFormat("  {0} = {1}\r\n", key, options[key]);
                    AddViewLog(log.ToString());
                    return;
                }
                // ----------------- Fallback ASCII -----------------
                if (crlf >= 0)
                {
                    string line = Encoding.ASCII.GetString(frame, 0, crlf);
                    AddViewLog("RX: " + line + "\r\n");
                }
                else
                {
                    AddViewLog("[WARN] Unknown frame (no CRLF)\r\n");
                }
            };
            parse();
        }

        private static readonly string[] SettingOptionKeys = {
            "SW_Version", "Raw_Gain", "Gamma", "Exposure", "LED_Left", "LED_Right",
            "MasterTilt_Rot_X", "MasterTilt_Rot_Y", "MasterTilt_Rot_Z", "MasterTilt_Rot_TX", "MasterTilt_Rot_TY", "MasterTilt_Rot_TZ",
            "OIS_Option", "Pseudo_OMM", "Master_Set_Tilt",
            "Prism_Coordinate_System", "Reverse_Camera", "Euler_Rotation", "Fiducial_Score"
        };

        private static bool IsSettingOptionFlag(string key)
        {
            return key == "OIS_Option" || key == "Pseudo_OMM" || key == "Master_Set_Tilt" || key == "Prism_Coordinate_System" || key == "Reverse_Camera" || key == "Euler_Rotation";
        }

        private static bool TryParseSettingOptions(string payload, out Dictionary<string, string> options, out string error)
        {
            options = new Dictionary<string, string>(StringComparer.Ordinal);
            error = "";
            if (string.IsNullOrWhiteSpace(payload)) { error = "payload empty"; return false; }
            foreach (char c in payload)
            {
                if (c >= 0x20 && c <= 0x7E && c != '@') continue;
                error = "invalid ASCII payload"; return false;
            }

            foreach (string item in payload.Split(','))
            {
                int equal = item.IndexOf('=');
                if (equal <= 0 || equal == item.Length - 1 || item.IndexOf('=', equal + 1) >= 0) { error = "invalid Name=Value pair"; return false; }
                string key = item.Substring(0, equal).Trim();
                string value = item.Substring(equal + 1).Trim();
                if (key.Length == 0 || value.Length == 0 || options.ContainsKey(key)) { error = "empty or duplicate field: " + key; return false; }
                options.Add(key, value);
            }

            for (int i = 0; i < SettingOptionKeys.Length; i++)
            {
                string key = SettingOptionKeys[i];
                string value;
                if (!options.TryGetValue(key, out value)) { error = "missing field: " + key; return false; }
                if (i == 0) continue; // SW_Version is a string, including its CSH prefix.
                if (IsSettingOptionFlag(key))
                {
                    if (value == "0" || value == "1") continue;
                    error = "invalid flag: " + key; return false;
                }
                double number;
                if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && !double.IsNaN(number) && !double.IsInfinity(number)) continue;
                error = "invalid number: " + key; return false;
            }
            return true;
        }

        private static int ReadInt32LE(byte[] buf, ref int offset)
        {
            int v = BitConverter.ToInt32(buf, offset);
            offset += 4;
            return v;
        }

        private static long ReadInt64LE(byte[] buf, ref int offset)
        {
            long v = BitConverter.ToInt64(buf, offset);
            offset += 8;
            return v;
        }

        private static double ReadDoubleLE(byte[] buf, ref int offset)
        {
            double v = BitConverter.ToDouble(buf, offset);
            offset += 8;
            return v;
        }

        // ===== Buttons =====

        private async void btnSendPS_Click(object sender, EventArgs e)
        {
            if (_client != null) await _client.SendCmdAsync("P_S@9");
        }

        private async void btnSendPS17_Click(object sender, EventArgs e)
        {
            if (_client != null) await _client.SendCmdAsync("P_S@17");
        }

        private async void btnSendRS_Click(object sender, EventArgs e)
        {
            if (_client == null) return;
            var n = txtFrame.Text.Trim();
            if (string.IsNullOrEmpty(n)) n = "1";
            await _client.SendAsciiAsync("R_S", n);
        }

        private async void btnSendRC_Click(object sender, EventArgs e)
        {
            if (_client == null) return;
            var n = txtFrame.Text.Trim();
            if (string.IsNullOrEmpty(n)) n = "1";
            await _client.SendAsciiAsync("R_C", n);
        }

        private async void btnSendDS_Click(object sender, EventArgs e)
        {
            if (_client != null) await _client.SendCmdAsync("D_S");
        }

        private async void btnSendMS_Click(object sender, EventArgs e)
        {
            if (_client != null) await _client.SendCmdAsync("M_S");
        }

        private void btnClear_Click(object sender, EventArgs e)
        {
            UI(() => txtLog.Clear());
        }

        private async void btnSendRV_Click(object sender, EventArgs e)
        {
            if (_client == null) return;

            int startIndex = 3;
            int endIndex = 50;
            string barcode = "ABCD1234";
            string sweepName = "CL_LAMP";

            string cmd = string.Format("R_V@{0}@{1}@{2}@{3}", startIndex, endIndex, barcode, sweepName);

            await _client.SendCmdAsync(cmd);

            AddViewLog(string.Format("R_V Send, Start:{0}, End:{1}, Barcode:{2}, Sweep:{3}\r\n", startIndex, endIndex, barcode, sweepName));
        }

        private async void btnSendRO_Click(object sender, EventArgs e)
        {
            if (_client == null) return;

            await _client.SendCmdAsync("R_O");

            AddViewLog("R_O Send\r\n");
        }
    }
}
