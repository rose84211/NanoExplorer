using System;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace NanoExplorer.Services
{
    /// <summary>
    /// 单实例 + 请求转发。
    ///
    /// 这是"接管系统"能否好用的关键：双击文件夹时 Shell 每次都会启动一个新进程，
    /// 如果不做单实例，每双击一次就多开一个窗口，反而比原生资源管理器更难用。
    /// 现在第二个进程只负责把路径通过命名管道丢给已运行的窗口开新标签，然后自己退出。
    /// </summary>
    public sealed class SingleInstanceBridge : IDisposable
    {
        private const string MutexName = @"Local\NanoExplorer.SingleInstance.v1";
        private const string PipeName = "NanoExplorer.Ipc.v1";

        public const string ActivateCommand = "ACTIVATE";
        public const string OpenCommand = "OPEN\t";

        private Mutex _mutex;
        private Thread _listener;
        private volatile bool _running;

        /// <summary>收到其他实例的请求。参数为原始负载（ACTIVATE 或 OPEN\t路径）。</summary>
        public event Action<string> RequestReceived;

        /// <summary>尝试成为第一个实例。false 表示已有实例在运行。</summary>
        public bool TryAcquire()
        {
            try
            {
                _mutex = new Mutex(true, MutexName, out bool createdNew);
                if (!createdNew)
                {
                    _mutex.Dispose();
                    _mutex = null;
                }

                return createdNew;
            }
            catch (Exception ex)
            {
                App.Diag("单实例互斥量创建失败: " + ex.Message);
                return true; // 互斥量不可用时宁可多开，也不要开不了
            }
        }

        public void StartListening()
        {
            if (_running) return;

            _running = true;
            _listener = new Thread(ListenLoop)
            {
                IsBackground = true,
                Name = "NanoExplorer.Ipc"
            };
            _listener.Start();
        }

        private void ListenLoop()
        {
            while (_running)
            {
                try
                {
                    using (NamedPipeServerStream server = CreateServer())
                    {
                        server.WaitForConnection();

                        using (var reader = new StreamReader(server))
                        {
                            string line = reader.ReadLine();
                            if (!string.IsNullOrEmpty(line))
                            {
                                Action<string> handler = RequestReceived;
                                if (handler != null) handler(line);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    App.Diag("IPC 监听异常: " + ex.Message);
                    Thread.Sleep(200);
                }
            }
        }

        /// <summary>
        /// 显式放宽管道的 DACL：0.9.18 起两个进程都是普通权限，默认 ACL 其实够用；
        /// 但用户可能自己"右键以管理员运行"开一个实例，而双击文件夹转发进来的是普通
        /// 权限进程，这时默认 ACL 可能连不上。命名管道不受 UIPI 限制，放宽到
        /// 已认证用户即可（仅本机 Local\ 命名空间）。
        /// </summary>
        private static NamedPipeServerStream CreateServer()
        {
            var security = new PipeSecurity();
            var authenticated = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
            security.AddAccessRule(new PipeAccessRule(
                authenticated,
                PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance,
                AccessControlType.Allow));

            return new NamedPipeServerStream(
                PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                PipeOptions.None, 0, 0, security);
        }

        /// <summary>把请求发给已运行的实例。返回 false 表示没连上（可能正在启动）。</summary>
        public static bool TrySend(string payload, int timeoutMs = 2500)
        {
            if (string.IsNullOrEmpty(payload)) payload = ActivateCommand;

            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);

            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    using (var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out))
                    {
                        client.Connect(400);

                        using (var writer = new StreamWriter(client) { AutoFlush = true })
                        {
                            writer.WriteLine(payload);
                        }

                        return true;
                    }
                }
                catch (Exception)
                {
                    // 对方可能刚刚退出或管道正忙，短暂等待后重试
                    Thread.Sleep(100);
                }
            }

            return false;
        }

        public void Dispose()
        {
            _running = false;

            try
            {
                if (_mutex != null)
                {
                    _mutex.ReleaseMutex();
                    _mutex.Dispose();
                    _mutex = null;
                }
            }
            catch (Exception) { }
        }
    }
}
