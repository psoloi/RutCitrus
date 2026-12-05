using RtCli.Modules.Extension;
using RtCli.Modules.Unit;
using Spectre.Console;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RtCli.Modules.Function
{
    internal class RconClient
    {
        private TcpClient? _tcpClient;
        private NetworkStream? _stream;
        private int _requestId = 0;
        private readonly object _sendLock = new object();

        public bool IsConnected => _tcpClient?.Connected == true;

        private const int PacketTypeLogin = 3;
        private const int PacketTypeCommand = 2;

        /// <summary>连接超时(毫秒)</summary>
        private const int ConnectTimeoutMs = 5000;
        /// <summary>读超时(毫秒): 远端无响应时必须超时, 否则 Read 会永久阻塞并持有 _sendLock</summary>
        private const int ReadTimeoutMs = 15000;
        /// <summary>写超时(毫秒)</summary>
        private const int WriteTimeoutMs = 10000;
        /// <summary>认证/命令响应前允许跳过的无关包数量(如部分实现先发的空响应包)</summary>
        private const int MaxSkippedPackets = 2;

        public bool Connect(string host, int port, string password)
        {
            // 与 SendCommand 共用同一把锁, 避免连接建立/断开与命令收发交错
            lock (_sendLock)
            {
                try
                {
                    DisconnectCore();

                    _tcpClient = new TcpClient();
                    var result = _tcpClient.BeginConnect(host, port, null, null);
                    bool success = result.AsyncWaitHandle.WaitOne(TimeSpan.FromMilliseconds(ConnectTimeoutMs));

                    if (!success)
                    {
                        DisconnectCore();
                        return false;
                    }

                    _tcpClient.EndConnect(result);
                    _stream = _tcpClient.GetStream();
                    _stream.ReadTimeout = ReadTimeoutMs;
                    _stream.WriteTimeout = WriteTimeoutMs;

                    // 认证包使用独立的请求 ID, 便于区分"认证成功(同 ID)"与"认证失败(RequestId == -1)"
                    _requestId++;
                    int authRequestId = _requestId;
                    SendPacket(PacketTypeLogin, password);

                    RconPacket? response = null;
                    for (int i = 0; i <= MaxSkippedPackets; i++)
                    {
                        var packet = ReadPacket();
                        if (packet == null) break;
                        // RCON 协议: 认证失败时服务端返回 RequestId == -1(包类型仍为响应类型)
                        if (packet.RequestId == -1 || packet.RequestId == authRequestId)
                        {
                            response = packet;
                            break;
                        }
                        // 其他无关包(如空响应), 继续读取
                    }

                    if (response == null || response.RequestId == -1)
                    {
                        DisconnectCore();
                        return false;
                    }

                    return true;
                }
                catch
                {
                    DisconnectCore();
                    return false;
                }
            }
        }

        public string SendCommand(string command)
        {
            lock (_sendLock)
            {
                if (!IsConnected || _stream == null)
                    throw new InvalidOperationException("RCON 未连接");

                _requestId++;
                int requestId = _requestId;
                SendPacket(PacketTypeCommand, command);

                for (int i = 0; i <= MaxSkippedPackets; i++)
                {
                    var response = ReadPacket();
                    if (response == null)
                    {
                        // 读超时/连接断开: 立即拆除连接, 避免后续调用复用已失效的流
                        DisconnectCore();
                        throw new InvalidOperationException("RCON 读取响应失败(超时或连接已断开)");
                    }

                    if (response.RequestId == requestId)
                        return response.Body ?? "";
                }

                return "";
            }
        }

        public void Disconnect()
        {
            lock (_sendLock)
            {
                DisconnectCore();
            }
        }

        /// <summary>关闭底层连接(调用方需持有 _sendLock)</summary>
        private void DisconnectCore()
        {
            try
            {
                _stream?.Close();
                _stream = null;
                _tcpClient?.Close();
                _tcpClient = null;
            }
            catch { }
        }

        private void SendPacket(int type, string body)
        {
            if (_stream == null) return;

            byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
            int length = 4 + 4 + bodyBytes.Length + 2;

            using var ms = new MemoryStream();
            using var writer = new BinaryWriter(ms);

            writer.Write(length);
            writer.Write(_requestId);
            writer.Write(type);
            writer.Write(bodyBytes);
            writer.Write((byte)0);
            writer.Write((byte)0);

            _stream.Write(ms.ToArray(), 0, (int)ms.Length);
            _stream.Flush();
        }

        private RconPacket? ReadPacket()
        {
            if (_stream == null) return null;

            try
            {
                var lengthBuffer = new byte[4];
                int headerRead = 0;
                while (headerRead < 4)
                {
                    int read = _stream.Read(lengthBuffer, headerRead, 4 - headerRead);
                    if (read <= 0) return null;
                    headerRead += read;
                }

                int length = BitConverter.ToInt32(lengthBuffer, 0);
                if (length <= 0 || length > 65536) return null;

                var dataBuffer = new byte[length];
                int totalRead = 0;
                while (totalRead < length)
                {
                    int bytesRead = _stream.Read(dataBuffer, totalRead, length - totalRead);
                    if (bytesRead == 0) return null;
                    totalRead += bytesRead;
                }

                int requestId = BitConverter.ToInt32(dataBuffer, 0);
                int type = BitConverter.ToInt32(dataBuffer, 4);

                string body = "";
                if (length > 8)
                {
                    int bodyLength = length - 8 - 2;
                    if (bodyLength > 0)
                    {
                        body = Encoding.UTF8.GetString(dataBuffer, 8, bodyLength);
                    }
                }

                return new RconPacket { RequestId = requestId, Type = type, Body = body };
            }
            catch
            {
                return null;
            }
        }

        private class RconPacket
        {
            public int RequestId { get; set; }
            public int Type { get; set; }
            public string Body { get; set; } = "";
        }
    }

}
