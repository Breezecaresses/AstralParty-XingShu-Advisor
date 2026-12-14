using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace XingShu.Advisor.Protocol
{
    /// <summary>
    /// Non-blocking background TCP client for Phase 2 local ONNX inference sidecar
    /// (default 127.0.0.1:47820). Uses raw System.Net.Sockets.Socket (fully compatible with
    /// Unity's stripped System.dll and HybridCLR) with 4-byte big-endian length-prefixed UTF-8 JSON frames.
    /// Never blocks the Unity main thread; gracefully falls back to Phase 1 when offline.
    /// </summary>
    public sealed class AdvisorTcpClient : IDisposable
    {
        private const int MaxPayloadBytes = 256 * 1024;
        private readonly object _lock = new object();
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);

        private Thread _worker;
        private volatile bool _running;
        private volatile bool _enabled;
        private volatile bool _connected;
        private string _host = "127.0.0.1";
        private int _port = 47820;
        private string _pluginVersion = "0.1.0";

        private DecisionFrame _pendingFrame;
        private int _nextReqId = 1;
        private AdvisorResult _latestResult;
        private string _latestSignature = "";
        private string _statusText = "未启用（Phase 1 本地规则）";
        private double _lastLatencyMs;

        public bool IsEnabled => _enabled;
        public bool IsConnected => _connected;
        public string StatusText => _statusText;
        public double LastLatencyMs => _lastLatencyMs;
        public int Port => _port;

        public void Configure(bool enabled, string host, int port, string pluginVersion = "0.1.0")
        {
            string cleanHost = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim();
            int cleanPort = (port >= 1024 && port <= 65535) ? port : 47820;
            bool changed = cleanHost != _host || cleanPort != _port || enabled != _enabled;

            _host = cleanHost;
            _port = cleanPort;
            _pluginVersion = string.IsNullOrEmpty(pluginVersion) ? "0.1.0" : pluginVersion;
            _enabled = enabled;

            if (!enabled)
            {
                _connected = false;
                _statusText = "未启用（Phase 1 本地规则）";
                lock (_lock)
                {
                    _pendingFrame = null;
                    _latestResult = null;
                    _latestSignature = "";
                }
                return;
            }

            if (changed)
            {
                _statusText = "正在连接本地 ONNX 侧车 (" + _host + ":" + _port + ")...";
            }

            EnsureWorkerStarted();
            _wake.Set();
        }

        public void SubmitFrame(DecisionFrame frame)
        {
            if (!_enabled || frame == null || frame.Kind == DecisionKind.None) return;
            lock (_lock)
            {
                _pendingFrame = frame;
            }
            _wake.Set();
        }

        public bool TryGetLatestResult(string frameSignature, out AdvisorResult result)
        {
            result = null;
            if (!_enabled || string.IsNullOrEmpty(frameSignature)) return false;
            lock (_lock)
            {
                if (_latestResult != null && string.Equals(_latestSignature, frameSignature, StringComparison.Ordinal))
                {
                    result = _latestResult;
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Synchronous single-shot request helper for automated end-to-end integration tests.
        /// </summary>
        public static bool TryRequestSync(
            string host,
            int port,
            DecisionFrame frame,
            int timeoutMs,
            out AdvisorResult result,
            out string error)
        {
            result = null;
            error = "";
            Socket sock = null;
            try
            {
                sock = ConnectSocket(host, port, timeoutMs);
                if (sock == null)
                {
                    error = "connect timeout";
                    return false;
                }
                var sw = Stopwatch.StartNew();
                string req = AdvisorJsonCodec.SerializeInferRequest(frame, 1);
                SendFramedJson(sock, req);
                string resp = ReceiveFramedJson(sock);
                sw.Stop();
                if (AdvisorJsonCodec.TryParseSidecarReply(resp, frame, out result))
                {
                    if (result.LatencyMs <= 0.0) result.LatencyMs = sw.Elapsed.TotalMilliseconds;
                    return true;
                }
                error = "invalid reply payload";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                CloseSocket(ref sock);
            }
        }

        private void EnsureWorkerStarted()
        {
            lock (_lock)
            {
                if (_running && _worker != null && _worker.IsAlive) return;
                _running = true;
                _worker = new Thread(WorkerLoop)
                {
                    Name = "XingShuAdvisorTcp",
                    IsBackground = true,
                };
                _worker.Start();
            }
        }

        private void WorkerLoop()
        {
            Socket sock = null;
            int backoffMs = 500;

            while (_running)
            {
                if (!_enabled)
                {
                    CloseSocket(ref sock);
                    _connected = false;
                    _wake.WaitOne(500);
                    continue;
                }

                if (sock == null || !sock.Connected)
                {
                    CloseSocket(ref sock);
                    _connected = false;
                    if (!TryConnectAndHello(out sock))
                    {
                        _statusText = "侧车离线（已回退 Phase 1 本地规则）";
                        _wake.WaitOne(backoffMs);
                        backoffMs = Math.Min(5000, backoffMs + 500);
                        continue;
                    }
                    backoffMs = 500;
                    _connected = true;
                    _statusText = "已连接 Phase 2 ONNX 侧车 (" + _host + ":" + _port + ")";
                }

                DecisionFrame work = null;
                lock (_lock)
                {
                    work = _pendingFrame;
                    _pendingFrame = null;
                }

                if (work == null)
                {
                    _wake.WaitOne(120);
                    continue;
                }

                try
                {
                    int reqId = Interlocked.Increment(ref _nextReqId);
                    var sw = Stopwatch.StartNew();
                    string payload = AdvisorJsonCodec.SerializeInferRequest(work, reqId);
                    SendFramedJson(sock, payload);
                    string reply = ReceiveFramedJson(sock);
                    sw.Stop();

                    if (AdvisorJsonCodec.TryParseSidecarReply(reply, work, out AdvisorResult parsed))
                    {
                        _lastLatencyMs = sw.Elapsed.TotalMilliseconds;
                        if (parsed.LatencyMs <= 0.0) parsed.LatencyMs = _lastLatencyMs;
                        lock (_lock)
                        {
                            _latestResult = parsed;
                            _latestSignature = work.Signature ?? "";
                        }
                        _statusText = "ONNX 推理中 (" + _lastLatencyMs.ToString("0.0") + "ms)";
                    }
                }
                catch
                {
                    CloseSocket(ref sock);
                    _connected = false;
                    _statusText = "侧车断开，重连中（Phase 1 兜底）";
                }
            }

            CloseSocket(ref sock);
        }

        private bool TryConnectAndHello(out Socket sock)
        {
            sock = null;
            try
            {
                sock = ConnectSocket(_host, _port, 700);
                if (sock == null) return false;
                SendFramedJson(sock, AdvisorJsonCodec.SerializeHelloRequest(_pluginVersion, 1));
                string ack = ReceiveFramedJson(sock);
                if (string.IsNullOrEmpty(ack) || ack.IndexOf("\"ok\":true", StringComparison.Ordinal) < 0)
                {
                    CloseSocket(ref sock);
                    return false;
                }
                return true;
            }
            catch
            {
                CloseSocket(ref sock);
                return false;
            }
        }

        private static Socket ConnectSocket(string host, int port, int timeoutMs)
        {
            if (!IPAddress.TryParse(host, out IPAddress ip))
            {
                ip = IPAddress.Loopback;
            }
            var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                var ar = sock.BeginConnect(new IPEndPoint(ip, port), null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs, false))
                {
                    CloseSocket(ref sock);
                    return null;
                }
                sock.EndConnect(ar);
                sock.NoDelay = true;
                sock.ReceiveTimeout = Math.Max(1000, timeoutMs);
                sock.SendTimeout = Math.Max(1000, timeoutMs);
                return sock;
            }
            catch
            {
                CloseSocket(ref sock);
                return null;
            }
        }

        private static void SendFramedJson(Socket sock, string json)
        {
            byte[] body = Encoding.UTF8.GetBytes(json);
            int len = body.Length;
            byte[] packet = new byte[4 + len];
            packet[0] = (byte)((len >> 24) & 0xFF);
            packet[1] = (byte)((len >> 16) & 0xFF);
            packet[2] = (byte)((len >> 8) & 0xFF);
            packet[3] = (byte)(len & 0xFF);
            Buffer.BlockCopy(body, 0, packet, 4, len);

            int sent = 0;
            while (sent < packet.Length)
            {
                int n = sock.Send(packet, sent, packet.Length - sent, SocketFlags.None);
                if (n <= 0) throw new IOException("Socket send closed.");
                sent += n;
            }
        }

        private static string ReceiveFramedJson(Socket sock)
        {
            byte[] header = ReceiveExact(sock, 4);
            int len = (header[0] << 24) | (header[1] << 16) | (header[2] << 8) | header[3];
            if (len <= 0 || len > MaxPayloadBytes)
            {
                throw new InvalidDataException("Invalid frame length: " + len);
            }
            byte[] body = ReceiveExact(sock, len);
            return Encoding.UTF8.GetString(body);
        }

        private static byte[] ReceiveExact(Socket sock, int count)
        {
            byte[] buf = new byte[count];
            int offset = 0;
            while (offset < count)
            {
                int n = sock.Receive(buf, offset, count - offset, SocketFlags.None);
                if (n <= 0) throw new EndOfStreamException("Peer closed TCP socket.");
                offset += n;
            }
            return buf;
        }

        private static void CloseSocket(ref Socket sock)
        {
            if (sock == null) return;
            try { sock.Shutdown(SocketShutdown.Both); } catch { }
            try { sock.Close(); } catch { }
            sock = null;
        }

        public void Dispose()
        {
            _running = false;
            _enabled = false;
            try { _wake.Set(); } catch { }
            try
            {
                if (_worker != null && _worker.IsAlive)
                {
                    _worker.Join(300);
                }
            }
            catch { }
            try { _wake.Close(); } catch { }
        }
    }
}
