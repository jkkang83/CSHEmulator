using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace CSHServer
{
    public partial class Form1 : Form
    {
        public Network Network = new Network();
        public int RunNum = 1;

        private System.Windows.Forms.Timer _netTimer;
        private const int MaxLogChars = 200000;
        private const int MaxFrameCount = 12000;
        private const string SimulatorSwVersion = "CSH26102202";
        // Simulation values only; change these constants to test A_O options and negative scores.
        private const bool SimulatorPrismCoordinateSystem = false;
        private const bool SimulatorReverseCamera = false;
        private const bool SimulatorEulerRotation = false;
        private const double SimulatorFiducialScore = 0.0;

        // true  : X,Y,Z, COMP_TX,COMP_TY,COMP_TZ, TX,TY,TZ
        // false : X,Y,Z, TX,TY,TZ, COMP_TX,COMP_TY,COMP_TZ
        private bool _oisOption = true;

        // false : Normal 9 arrays
        // true  : Pseudo OMM 17 arrays
        private bool _pseudoOMM = false;

        private void InitNetworkLamp()
        {
            _netTimer = new System.Windows.Forms.Timer();
            _netTimer.Interval = 1000;
            _netTimer.Tick += (s, e) =>
            {
                if (IsDisposed || !IsHandleCreated) return;

                bool anyAlive = false;

                try
                {
                    List<TcpClient> clients = Network.GetConnectedClients();

                    foreach (TcpClient c in clients)
                    {
                        if (Network.IsClientAlive(c))
                        {
                            anyAlive = true;
                            break;
                        }
                    }
                }
                catch
                {
                }

                lblNetwork.BackColor = anyAlive ? Color.Blue : Color.Red;
            };

            _netTimer.Start();
        }

        public Form1()
        {
            InitializeComponent();
            InitNetworkLamp();

            Network.FrameReceived += Network_FrameReceived;
            Network.LogEmitted += Network_LogEmitted;

            if (!int.TryParse(ServerPort.Text, out var _)) ServerPort.Text = "5000";
        }

        private void Network_LogEmitted(object sender, string e)
        {
            AddViewLog(e);
        }

        public void AddViewLog(string lstr)
        {
            Action write = () =>
            {
                string ts = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");

                if (txtLog.TextLength > MaxLogChars) txtLog.Clear();

                txtLog.AppendText(string.Format("{0}, {1}{2}", ts, lstr, lstr.EndsWith("\r\n") ? "" : "\r\n"));
                txtLog.SelectionStart = txtLog.TextLength;
                txtLog.ScrollToCaret();
            };

            if (InvokeRequired) BeginInvoke((MethodInvoker)(() => write()));
            else write();
        }

        public void ClearAllLog()
        {
            if (InvokeRequired) BeginInvoke((MethodInvoker)(() => txtLog.Text = ""));
            else txtLog.Text = "";
        }

        private string[] ParseFrame(byte[] raw)
        {
            string text = Encoding.ASCII.GetString(raw).TrimEnd('\r', '\n');
            if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();
            return text.Split('@');
        }

        private void UI(Action a)
        {
            if (InvokeRequired) BeginInvoke(a);
            else a();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);

            int port;
            if (!int.TryParse(ServerPort.Text, out port)) port = 5000;

            try
            {
                Network.EnableMonitorPing = false;
                Network.SingleClientMode = true;

                Network.StartServer(port);
                AddViewLog(string.Format("Server Listen Start (Port: {0})", port));
            }
            catch (Exception ex)
            {
                AddViewLog("[ERR] StartServer: " + ex.Message);
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            base.OnFormClosing(e);

            try
            {
                if (_netTimer != null)
                {
                    _netTimer.Stop();
                    _netTimer.Dispose();
                    _netTimer = null;
                }

                Network.FrameReceived -= Network_FrameReceived;
                Network.LogEmitted -= Network_LogEmitted;
                Network.StopServer();
            }
            catch
            {
            }
        }

        // ============================================================
        // A_R Result
        // ============================================================

        public class sSaveResultBin
        {
            public Int64 sTime;
            public int frameCount;
            public double fps;
            public double ledLeft;
            public double ledRight;
            public double testTime;

            public double[] X;
            public double[] Y;
            public double[] Z;

            public double[] TX;
            public double[] TY;
            public double[] TZ;

            public double[] CompTX;
            public double[] CompTY;
            public double[] CompTZ;

            public double[] OmmX;
            public double[] OmmY;
            public double[] OmmZ;
            public double[] OmmTZ;

            public double[] OmmrX;
            public double[] OmmrY;
            public double[] OmmrZ;
            public double[] OmmrTZ;
        }

        public byte[] MakeSaveResult(int frameCnt, bool pseudoOMM, bool oisOption)
        {
            const int headerSize = 44;
            int arrayCount = pseudoOMM ? 17 : 9;

            byte[] dataBuf = new byte[headerSize + frameCnt * sizeof(double) * arrayCount];

            double umscale = 5.5 / 0.30;
            double minscale = 180.0 / Math.PI * 60.0;

            sSaveResultBin sResult = new sSaveResultBin();

            sResult.sTime = DateTimeOffset.Now.ToUnixTimeSeconds();
            sResult.frameCount = frameCnt;
            sResult.fps = 1000.0;
            sResult.ledLeft = 2.7;
            sResult.ledRight = 2.7;
            sResult.testTime = 10.0;

            sResult.X = new double[frameCnt];
            sResult.Y = new double[frameCnt];
            sResult.Z = new double[frameCnt];

            sResult.TX = new double[frameCnt];
            sResult.TY = new double[frameCnt];
            sResult.TZ = new double[frameCnt];

            sResult.CompTX = new double[frameCnt];
            sResult.CompTY = new double[frameCnt];
            sResult.CompTZ = new double[frameCnt];

            if (pseudoOMM)
            {
                sResult.OmmX = new double[frameCnt];
                sResult.OmmY = new double[frameCnt];
                sResult.OmmZ = new double[frameCnt];
                sResult.OmmTZ = new double[frameCnt];

                sResult.OmmrX = new double[frameCnt];
                sResult.OmmrY = new double[frameCnt];
                sResult.OmmrZ = new double[frameCnt];
                sResult.OmmrTZ = new double[frameCnt];
            }

            for (int i = 0; i < frameCnt; i++)
            {
                sResult.X[i] = 1.0 * i * umscale;
                sResult.Y[i] = 2.0 * i * umscale;
                sResult.Z[i] = 3.0 * i * umscale;

                sResult.TX[i] = 0.10 * i * minscale;
                sResult.TY[i] = 0.20 * i * minscale;
                sResult.TZ[i] = 0.30 * i * minscale;

                sResult.CompTX[i] = 0.01 * i * minscale;
                sResult.CompTY[i] = 0.02 * i * minscale;
                sResult.CompTZ[i] = 0.03 * i * minscale;

                if (pseudoOMM)
                {
                    sResult.OmmX[i] = 10.0 + i;
                    sResult.OmmY[i] = 20.0 + i;
                    sResult.OmmZ[i] = 30.0 + i;
                    sResult.OmmTZ[i] = 40.0 + i;

                    sResult.OmmrX[i] = 50.0 + i;
                    sResult.OmmrY[i] = 60.0 + i;
                    sResult.OmmrZ[i] = 70.0 + i;
                    sResult.OmmrTZ[i] = 80.0 + i;
                }
            }

            int offset = 0;

            WriteInt64(dataBuf, ref offset, sResult.sTime);
            WriteInt32(dataBuf, ref offset, sResult.frameCount);
            WriteDouble(dataBuf, ref offset, sResult.fps);
            WriteDouble(dataBuf, ref offset, sResult.ledLeft);
            WriteDouble(dataBuf, ref offset, sResult.ledRight);
            WriteDouble(dataBuf, ref offset, sResult.testTime);

            WriteDoubleArray(dataBuf, ref offset, sResult.X);
            WriteDoubleArray(dataBuf, ref offset, sResult.Y);
            WriteDoubleArray(dataBuf, ref offset, sResult.Z);

            if (oisOption)
            {
                WriteDoubleArray(dataBuf, ref offset, sResult.CompTX);
                WriteDoubleArray(dataBuf, ref offset, sResult.CompTY);
                WriteDoubleArray(dataBuf, ref offset, sResult.CompTZ);

                WriteDoubleArray(dataBuf, ref offset, sResult.TX);
                WriteDoubleArray(dataBuf, ref offset, sResult.TY);
                WriteDoubleArray(dataBuf, ref offset, sResult.TZ);
            }
            else
            {
                WriteDoubleArray(dataBuf, ref offset, sResult.TX);
                WriteDoubleArray(dataBuf, ref offset, sResult.TY);
                WriteDoubleArray(dataBuf, ref offset, sResult.TZ);

                WriteDoubleArray(dataBuf, ref offset, sResult.CompTX);
                WriteDoubleArray(dataBuf, ref offset, sResult.CompTY);
                WriteDoubleArray(dataBuf, ref offset, sResult.CompTZ);
            }

            if (pseudoOMM)
            {
                WriteDoubleArray(dataBuf, ref offset, sResult.OmmX);
                WriteDoubleArray(dataBuf, ref offset, sResult.OmmY);
                WriteDoubleArray(dataBuf, ref offset, sResult.OmmZ);
                WriteDoubleArray(dataBuf, ref offset, sResult.OmmTZ);

                WriteDoubleArray(dataBuf, ref offset, sResult.OmmrX);
                WriteDoubleArray(dataBuf, ref offset, sResult.OmmrY);
                WriteDoubleArray(dataBuf, ref offset, sResult.OmmrZ);
                WriteDoubleArray(dataBuf, ref offset, sResult.OmmrTZ);
            }

            if (offset != dataBuf.Length) throw new InvalidOperationException(string.Format("A_R payload size mismatch. Write={0}, Buffer={1}", offset, dataBuf.Length));

            SaveResultCsv(sResult, pseudoOMM, frameCnt);

            return dataBuf;
        }

        // ============================================================
        // A_O Setting Option
        // ASCII Name=Value pairs; SW_Version first, no trailing comma
        // ============================================================

        public byte[] MakeSettingOptionData()
        {
            double offsetX = 1.0;
            double offsetY = 2.0;
            double offsetZ = 3.0;
            double offsetTX = 4.0;
            double offsetTY = 5.0;
            double offsetTZ = 6.0;

            bool masterSetTilt = offsetX != 0 || offsetY != 0 || offsetZ != 0 || offsetTX != 0 || offsetTY != 0 || offsetTZ != 0;

            StringBuilder sb = new StringBuilder("SW_Version=" + SimulatorSwVersion);
            Action<string, double> AddValue = (name, value) => sb.Append(',').Append(name).Append('=').Append(value.ToString("R", CultureInfo.InvariantCulture));

            AddValue("Raw_Gain", 33.0);
            AddValue("Gamma", 0.9);
            AddValue("Exposure", 73.0);
            AddValue("LED_Left", 3.5);
            AddValue("LED_Right", 3.5);
            AddValue("MasterTilt_Rot_X", offsetX);
            AddValue("MasterTilt_Rot_Y", offsetY);
            AddValue("MasterTilt_Rot_Z", offsetZ);
            AddValue("MasterTilt_Rot_TX", offsetTX);
            AddValue("MasterTilt_Rot_TY", offsetTY);
            AddValue("MasterTilt_Rot_TZ", offsetTZ);
            AddValue("OIS_Option", _oisOption ? 1 : 0);
            AddValue("Pseudo_OMM", _pseudoOMM ? 1 : 0);
            AddValue("Master_Set_Tilt", masterSetTilt ? 1 : 0);
            AddValue("Prism_Coordinate_System", SimulatorPrismCoordinateSystem ? 1 : 0);
            AddValue("Reverse_Camera", SimulatorReverseCamera ? 1 : 0);
            AddValue("Euler_Rotation", SimulatorEulerRotation ? 1 : 0);
            AddValue("Fiducial_Score", SimulatorFiducialScore);

            return Encoding.ASCII.GetBytes(sb.ToString());
        }

        // ============================================================
        // Binary Writer
        // ============================================================

        private static void WriteInt32(byte[] destination, ref int offset, int value)
        {
            byte[] data = BitConverter.GetBytes(value);
            Buffer.BlockCopy(data, 0, destination, offset, data.Length);
            offset += data.Length;
        }

        private static void WriteInt64(byte[] destination, ref int offset, long value)
        {
            byte[] data = BitConverter.GetBytes(value);
            Buffer.BlockCopy(data, 0, destination, offset, data.Length);
            offset += data.Length;
        }

        private static void WriteDouble(byte[] destination, ref int offset, double value)
        {
            byte[] data = BitConverter.GetBytes(value);
            Buffer.BlockCopy(data, 0, destination, offset, data.Length);
            offset += data.Length;
        }

        private static void WriteDoubleArray(byte[] destination, ref int offset, double[] values)
        {
            if (values == null) return;

            for (int i = 0; i < values.Length; i++) WriteDouble(destination, ref offset, values[i]);
        }

        // ============================================================
        // CSV
        // ============================================================

        private void SaveResultCsv(sSaveResultBin result, bool pseudoOMM, int frameCnt)
        {
            DateTime dt = DateTime.Now;

            string dir = Path.Combine("C:\\CSHTest\\Data", dt.Year.ToString(), dt.Month.ToString(), dt.Day.ToString(), "A_RData");

            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

            string path = Path.Combine(dir, string.Format("ActroRawData_{0}_{1}.csv", frameCnt, DateTime.Now.ToString("HHmmss")));

            using (StreamWriter wr = new StreamWriter(path))
            {
                if (pseudoOMM) wr.WriteLine("X,Y,Z,TX,TY,TZ,CompTX,CompTY,CompTZ,OmmX,OmmY,OmmZ,OmmTZ,OmmrX,OmmrY,OmmrZ,OmmrTZ");
                else wr.WriteLine("X,Y,Z,TX,TY,TZ,CompTX,CompTY,CompTZ");

                for (int i = 0; i < frameCnt; i++)
                {
                    StringBuilder sb = new StringBuilder();

                    AppendCsv(sb, result.X[i]);
                    AppendCsv(sb, result.Y[i]);
                    AppendCsv(sb, result.Z[i]);
                    AppendCsv(sb, result.TX[i]);
                    AppendCsv(sb, result.TY[i]);
                    AppendCsv(sb, result.TZ[i]);
                    AppendCsv(sb, result.CompTX[i]);
                    AppendCsv(sb, result.CompTY[i]);
                    AppendCsv(sb, result.CompTZ[i]);

                    if (pseudoOMM)
                    {
                        AppendCsv(sb, result.OmmX[i]);
                        AppendCsv(sb, result.OmmY[i]);
                        AppendCsv(sb, result.OmmZ[i]);
                        AppendCsv(sb, result.OmmTZ[i]);
                        AppendCsv(sb, result.OmmrX[i]);
                        AppendCsv(sb, result.OmmrY[i]);
                        AppendCsv(sb, result.OmmrZ[i]);
                        AppendCsv(sb, result.OmmrTZ[i]);
                    }

                    wr.WriteLine(sb.ToString());
                }
            }
        }

        private static void AppendCsv(StringBuilder sb, double value)
        {
            if (sb.Length > 0) sb.Append(',');
            sb.Append(value.ToString("0.00", CultureInfo.InvariantCulture));
        }

        // ============================================================
        // A_D Mark Shift
        // ============================================================

        public byte[] MakeMarkShift()
        {
            byte[] dataBuf = new byte[sizeof(double) * 6];
            int offset = 0;

            WriteDouble(dataBuf, ref offset, 1.1);
            WriteDouble(dataBuf, ref offset, 2.2);
            WriteDouble(dataBuf, ref offset, 3.3);
            WriteDouble(dataBuf, ref offset, 4.4);
            WriteDouble(dataBuf, ref offset, 5.5);
            WriteDouble(dataBuf, ref offset, 6.6);

            return dataBuf;
        }

        // ============================================================
        // Network Receive
        // ============================================================

        private void Network_FrameReceived(object sender, Network.FrameReceivedEventArgs e)
        {
            string[] arry = ParseFrame(e.Frame);

            if (arry.Length == 0) return;

            string cmd = arry[0];

            switch (cmd)
            {
                case "P_S":
                    {
                        int value = 0;

                        _pseudoOMM = arry.Length > 1 && int.TryParse(arry[1], out value) && value == 17;

                        int dataCount = _pseudoOMM ? 17 : 9;

                        UI(() => AddViewLog(string.Format("P_S Receive, Data Count : {0}", dataCount)));

                        break;
                    }

                case "R_S":
                    {
                        int frameCnt;

                        if (!TryGetFrameCount(arry, "R_S", out frameCnt)) break;

                        UI(() => AddViewLog(string.Format("[{0}] - R_S Receive, trg :{1}", RunNum++, frameCnt)));

                        SendAS(e.Client);
                        SendAR(e.Client, frameCnt);

                        break;
                    }

                case "R_C":
                    {
                        int frameCnt;

                        if (!TryGetFrameCount(arry, "R_C", out frameCnt)) break;

                        Thread.Sleep(1);

                        UI(() => AddViewLog(string.Format("[{0}] - R_C Receive, trg :{1}", RunNum++, frameCnt)));

                        SendAS(e.Client);
                        SendAR(e.Client, frameCnt);

                        break;
                    }

                // ====================================================
                // Setting Option Request
                // R_O@\r\n
                // ====================================================

                case "R_O":
                    {
                        UI(() => AddViewLog("R_O Receive"));

                        SendAO(e.Client);

                        break;
                    }

                // ====================================================
                // Vision Image Save Request
                //
                // R_V@Start_Index@End_Index@Barcode@Sweep_name@\r\n
                //
                // Simulation Server에서는 실제 영상 저장은 수행하지 않고
                // 정상 요청이면 저장 완료를 가정하여 A_V를 반환한다.
                // ====================================================

                case "R_V":
                    {
                        int startIndex;
                        int endIndex;

                        if (arry.Length < 5)
                        {
                            UI(() => AddViewLog("[WARN] R_V Invalid Parameter"));
                            break;
                        }

                        if (!int.TryParse(arry[1], out startIndex) || !int.TryParse(arry[2], out endIndex))
                        {
                            UI(() => AddViewLog("[WARN] R_V Invalid Index"));
                            break;
                        }

                        if (startIndex < 0 || endIndex < startIndex || endIndex >= MaxFrameCount)
                        {
                            UI(() => AddViewLog(string.Format("[WARN] R_V Invalid Image Range : {0} ~ {1}", startIndex, endIndex)));
                            break;
                        }

                        string barcode = arry[3].Trim();
                        string sweepName = arry[4].Trim();

                        if (string.IsNullOrWhiteSpace(barcode) || string.IsNullOrWhiteSpace(sweepName))
                        {
                            UI(() => AddViewLog("[WARN] R_V Barcode or Sweep Name Empty"));
                            break;
                        }

                        UI(() => AddViewLog(string.Format("R_V Receive, Start:{0}, End:{1}, Barcode:{2}, Sweep:{3}", startIndex, endIndex, barcode, sweepName)));

                        SendAV(e.Client);

                        break;
                    }

                case "D_S":
                    {
                        UI(() => AddViewLog("D_S Receive"));

                        byte[] data = MakeMarkShift();
                        byte[] head = Encoding.ASCII.GetBytes("A_D@6@");
                        byte[] tail = Encoding.ASCII.GetBytes("@\r\n");
                        byte[] sendBuf = new byte[head.Length + data.Length + tail.Length];

                        Buffer.BlockCopy(head, 0, sendBuf, 0, head.Length);
                        Buffer.BlockCopy(data, 0, sendBuf, head.Length, data.Length);
                        Buffer.BlockCopy(tail, 0, sendBuf, head.Length + data.Length, tail.Length);

                        UI(() => AddViewLog("A_D Send"));

                        Network.SendDataToClient(e.Client, sendBuf);

                        break;
                    }

                case "M_S":
                    {
                        UI(() => {
                            ClearAllLog();
                            RunNum = 0;
                            AddViewLog("Mark ID : 3 Send");
                        });

                        byte[] sendBuf = Encoding.ASCII.GetBytes("A_M@3@\r\n");

                        Network.SendDataToClient(e.Client, sendBuf);

                        break;
                    }

                case "B_U":
                    {
                        int val;

                        if (arry.Length >= 2 && int.TryParse(arry[1], out val)) UI(() => AddViewLog(val == 0 ? "Base Down" : "Base Up"));

                        break;
                    }

                case "P_L":
                case "S_L":
                case "C_L":
                case "D_L":
                    {
                        int val;

                        if (arry.Length >= 2 && int.TryParse(arry[1], out val))
                        {
                            string msg;

                            if (cmd == "P_L") msg = val == 0 ? "Pogo Pin Unload" : "Pogo Pin load";
                            else if (cmd == "S_L") msg = val == 0 ? "Side Push Unload" : "Side Push load";
                            else if (cmd == "C_L") msg = val == 0 ? "Cam Side Push Unload" : "Cam Side Push load";
                            else msg = val == 0 ? "All Dln Unload" : "All Dln load";

                            UI(() => AddViewLog(msg));
                        }

                        break;
                    }

                case "A_P":
                    UI(() => AddViewLog("A_P Receive"));
                    break;

                case "A_C":
                case "A_H":
                case "A_G":
                    break;
            }
        }

        // ============================================================
        // Frame Count
        // ============================================================

        private bool TryGetFrameCount(string[] arry, string cmd, out int frameCnt)
        {
            frameCnt = 0;

            if (arry.Length < 2)
            {
                UI(() => AddViewLog(string.Format("[WARN] {0} missing arg", cmd)));
                return false;
            }

            if (!int.TryParse(arry[1], out frameCnt))
            {
                UI(() => AddViewLog(string.Format("[WARN] {0} arg parse fail", cmd)));
                return false;
            }

            if (frameCnt <= 0 || frameCnt > MaxFrameCount)
            {
                string msg = string.Format("[WARN] {0} invalid frame count : {1}", cmd, frameCnt);
                UI(() => AddViewLog(msg));
                return false;
            }

            return true;
        }

        // ============================================================
        // A_R Send
        // ============================================================

        private void SendAS(TcpClient client)
        {
            Network.SendDataToClient(client, Encoding.ASCII.GetBytes("A_S@\r\n"));
            UI(() => AddViewLog("A_S Send"));
        }

        private void SendAR(TcpClient client, int frameCnt)
        {
            byte[] payload = MakeSaveResult(frameCnt, _pseudoOMM, _oisOption);
            byte[] head = Encoding.ASCII.GetBytes(string.Format("A_R@{0}@", frameCnt));
            byte[] tail = Encoding.ASCII.GetBytes("@\r\n");
            byte[] sendBuf = new byte[head.Length + payload.Length + tail.Length];

            Buffer.BlockCopy(head, 0, sendBuf, 0, head.Length);
            Buffer.BlockCopy(payload, 0, sendBuf, head.Length, payload.Length);
            Buffer.BlockCopy(tail, 0, sendBuf, head.Length + payload.Length, tail.Length);

            UI(() => AddViewLog(string.Format("A_R Send : Frame={0}, DataCnt={1}, OIS={2}, Bytes={3}", frameCnt, _pseudoOMM ? 17 : 9, _oisOption, sendBuf.Length)));

            Network.SendDataToClient(client, sendBuf);
        }

        // ============================================================
        // A_O Send
        //
        // A_O@SW_Version=...,Raw_Gain=...,...,Fiducial_Score=0@\r\n
        // ============================================================

        private void SendAO(TcpClient client)
        {
            byte[] payload = MakeSettingOptionData();
            byte[] head = Encoding.ASCII.GetBytes("A_O@");
            byte[] tail = Encoding.ASCII.GetBytes("@\r\n");
            byte[] sendBuf = new byte[head.Length + payload.Length + tail.Length];

            Buffer.BlockCopy(head, 0, sendBuf, 0, head.Length);
            Buffer.BlockCopy(payload, 0, sendBuf, head.Length, payload.Length);
            Buffer.BlockCopy(tail, 0, sendBuf, head.Length + payload.Length, tail.Length);

            UI(() => AddViewLog(string.Format("A_O Send : Payload={0}, Total={1} Bytes, {2}", payload.Length, sendBuf.Length, Encoding.ASCII.GetString(sendBuf).TrimEnd('\r', '\n'))));

            Network.SendDataToClient(client, sendBuf);
        }

        // ============================================================
        // A_V Send
        //
        // Vision Image Save Complete
        // ============================================================

        private void SendAV(TcpClient client)
        {
            byte[] sendBuf = Encoding.ASCII.GetBytes("A_V@\r\n");

            Network.SendDataToClient(client, sendBuf);

            UI(() => AddViewLog("A_V Send - Image Save Complete"));
        }

        private void btnClear_Click(object sender, EventArgs e)
        {
            ClearAllLog();
        }
    }
}