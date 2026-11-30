using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DiskSort
{
    internal sealed class FileRec
    {
        public string Name;
        public string Path;
        public long Size;
        public long Mtime;
    }

    internal sealed class DriveInfoRec
    {
        public string Id;
        public string Label;
        public long Total;
        public long Free;
    }

    internal struct DirEntry
    {
        public string Name;
        public int Parent;
        public int FirstChild;
        public int LastChild;
        public int NextSibling;
        public int ChildCount;
        public long Size;
        public long DirectSize;
        public int DirectFiles;
        public bool Deleted;
    }

    internal struct PendingDir
    {
        public int Id;
        public string Path;
    }

    internal static class Program
    {
        internal const string Version = "1.1.0"; // rewritten by scripts/release.ts

        private const int TopN = 5000;
        private const int CacheMagic = 0x44534F52; // "DSOR"
        private const int CacheVersion = 2;
        private const int ChildLimit = 5000;
        private const int FileLimit = 2000;
        /// <summary>One walker per physical core measured fastest; DISKSORT_THREADS overrides it.</summary>
        private static readonly int WorkerCount = WorkerCountFor(Environment.ProcessorCount);

        private static int WorkerCountFor(int processors)
        {
            int requested;
            string raw = Environment.GetEnvironmentVariable("DISKSORT_THREADS");
            if (int.TryParse(raw, out requested) && requested >= 1 && requested <= 64) return requested;
            return Math.Max(4, Math.Min(12, processors / 2));
        }
        private const string AppId = "disksort";
        private const string Repo = "Beeferbeanserer/disksort";
        private const string ReleasesUrl = "https://github.com/" + Repo + "/releases";

        private static readonly object LogGate = new object();
        private static readonly object SessionGate = new object();
        private static volatile ScanSession _lastTree;

        private static void Log(string message)
        {
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiskSort");
                Directory.CreateDirectory(dir);
                lock (LogGate)
                {
                    File.AppendAllText(
                        Path.Combine(dir, "app.log"),
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " " + message + Environment.NewLine);
                }
            }
            catch
            {
            }
        }

        private static string CachePath(string driveId)
        {
            var name = new StringBuilder("scan-");
            for (int i = 0; i < driveId.Length; i++)
            {
                char c = driveId[i];
                name.Append(char.IsLetterOrDigit(c) ? c : '-');
            }

            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiskSort");
            return Path.Combine(dir, name + ".bin");
        }

        private static readonly string ManifestUrl =
            NonEmpty(Environment.GetEnvironmentVariable("DISKSORT_UPDATE_URL")) ??
            ("https://github.com/" + Repo + "/releases/latest/download/update.json");

        private static int _port = 4817;

        /* ------------------------------------------------------------- startup -- */

        [STAThread]
        private static void Main()
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
            catch
            {
            }
            ServicePointManager.Expect100Continue = false;

            int parsedPort;
            if (int.TryParse(Environment.GetEnvironmentVariable("DISKSORT_PORT"), out parsedPort) && parsedPort > 0)
            {
                _port = parsedPort;
            }

            bool silent = Environment.GetEnvironmentVariable("DISKSORT_SILENT") == "1";

            Log("start version=" + Version + " port=" + _port + " silent=" + silent +
                " pid=" + Process.GetCurrentProcess().Id + " temp=" + Path.GetTempPath());

            // Started by the "Restart as administrator" button: the old copy is still finishing its
            // answer and holds the port for a moment, so wait for it instead of bowing out.
            bool takeover = false;
            string[] arguments = Environment.GetCommandLineArgs();
            for (int i = 1; i < arguments.Length; i++)
                if (string.Equals(arguments[i], "--elevated", StringComparison.OrdinalIgnoreCase)) takeover = true;

            if (!takeover && AlreadyRunning())
            {
                Log("another instance answered on port " + _port + "; showing its window");
                if (!silent) OpenWindow();
                return;
            }

            // Windows only exposes the NTFS file table to administrators; without it every scan walks
            // the folders instead of reading the index in a couple of seconds. Ask once at launch so
            // starting the app from a shortcut still gets the fast scan.
            if (!takeover && !silent && !IsElevated() &&
                Environment.GetEnvironmentVariable("DISKSORT_NO_ELEVATE") != "1")
            {
                try
                {
                    var elevated = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location);
                    elevated.UseShellExecute = true;
                    elevated.Verb = "runas";
                    elevated.Arguments = "--elevated";
                    Process.Start(elevated);
                    Log("not elevated; asked Windows to restart as administrator");
                    return;
                }
                catch (Exception error)
                {
                    Log("elevation refused (" + error.Message + "); scanning without admin rights");
                }
            }

            // The previous process may still hold the socket for a moment after
            // an update, so keep retrying instead of exiting on the first miss.
            // If another copy turns out to be answering, show its window right away
            // rather than waiting out the whole retry budget.
            Socket listener = null;
            int attempts = takeover ? 150 : 40;
            for (int attempt = 0; attempt < attempts && listener == null; attempt++)
            {
                try
                {
                    listener = Bind(_port);
                    if (attempt > 0) Log("bound port " + _port + " on attempt " + (attempt + 1));
                }
                catch (Exception error)
                {
                    if (!takeover && attempt % 4 == 0 && AlreadyRunning())
                    {
                        Log("another instance answered on port " + _port + " while binding; showing its window");
                        if (!silent) OpenWindow();
                        return;
                    }
                    if (attempt % 20 == 0) Log("port " + _port + " busy (attempt " + (attempt + 1) + "): " + error.Message);
                    Thread.Sleep(200);
                }
            }

            if (listener == null)
            {
                Log("could not listen on " + _port + " after retries");
                if (!silent) OpenWindow();
                return;
            }
            _listener = listener;
            Log("listening on 127.0.0.1:" + _port);

            var accept = new Thread(() => AcceptLoop(listener));
            accept.IsBackground = true;
            accept.Start();

            if (!silent) OpenWindow();

            var updates = new Thread(UpdateLoop);
            updates.IsBackground = true;
            updates.Start();

            Thread.Sleep(Timeout.Infinite);
        }

        private static Socket _listener;

        private static Socket Bind(int port)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
                socket.Listen(128);
                return socket;
            }
            catch
            {
                try { socket.Close(); } catch { }
                throw;
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            public int cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcess(
            string applicationName,
            StringBuilder commandLine,
            IntPtr processAttributes,
            IntPtr threadAttributes,
            bool inheritHandles,
            uint creationFlags,
            IntPtr environment,
            string currentDirectory,
            ref StartupInfo startupInfo,
            out ProcessInformation processInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        /// <summary>
        /// Starts the update batch with no handle inheritance: if the child inherits
        /// this process's listening socket, the port stays bound after we exit and
        /// the replacement copy cannot serve.
        /// </summary>
        private static bool StartDetached(string commandLine)
        {
            var startup = new StartupInfo();
            startup.cb = Marshal.SizeOf(typeof(StartupInfo));
            ProcessInformation info;
            const uint createNoWindow = 0x08000000;
            bool started = CreateProcess(
                null,
                new StringBuilder(commandLine),
                IntPtr.Zero,
                IntPtr.Zero,
                false,
                createNoWindow,
                IntPtr.Zero,
                Path.GetTempPath(),
                ref startup,
                out info);
            if (!started) return false;
            CloseHandle(info.hProcess);
            CloseHandle(info.hThread);
            return true;
        }

        private static string NonEmpty(string value)
        {
            return string.IsNullOrEmpty(value) ? null : value.Trim();
        }

        private static string BaseUrl()
        {
            return "http://127.0.0.1:" + _port.ToString(CultureInfo.InvariantCulture);
        }

        private static bool AlreadyRunning()
        {
            try
            {
                using (var client = new TcpClient())
                {
                    IAsyncResult connect = client.BeginConnect(IPAddress.Loopback, _port, null, null);
                    if (!connect.AsyncWaitHandle.WaitOne(700)) return false;
                    client.EndConnect(connect);

                    using (NetworkStream stream = client.GetStream())
                    {
                        stream.ReadTimeout = 500;
                        byte[] request = Encoding.ASCII.GetBytes(
                            "GET /api/version HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
                        stream.Write(request, 0, request.Length);

                        // Headers and body can arrive in separate reads, so keep reading
                        // until the body shows up instead of trusting the first packet.
                        var text = new StringBuilder(512);
                        var buffer = new byte[1024];
                        int deadline = Environment.TickCount + 1500;
                        while (Environment.TickCount < deadline)
                        {
                            int read;
                            try
                            {
                                read = stream.Read(buffer, 0, buffer.Length);
                            }
                            catch (IOException)
                            {
                                break;
                            }
                            if (read <= 0) break;
                            text.Append(Encoding.ASCII.GetString(buffer, 0, read));
                            if (text.ToString().IndexOf("\"app\":\"" + AppId + "\"", StringComparison.Ordinal) >= 0) return true;
                        }
                        return false;
                    }
                }
            }
            catch
            {
                return false;
            }
        }

        private static void OpenWindow()
        {
            string[] candidates =
            {
                @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
                @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
            };

            foreach (string exe in candidates)
            {
                if (!File.Exists(exe)) continue;
                try
                {
                    var info = new ProcessStartInfo(exe);
                    info.Arguments = "--app=" + BaseUrl() + " --window-size=1440,940";
                    info.UseShellExecute = false;
                    Process.Start(info);
                    return;
                }
                catch
                {
                }
            }

            try
            {
                Process.Start(new ProcessStartInfo(BaseUrl()) { UseShellExecute = true });
            }
            catch
            {
            }
        }

        /* --------------------------------------------------------------- http -- */

        private static void AcceptLoop(Socket listener)
        {
            while (true)
            {
                try
                {
                    Socket client = listener.Accept();
                    ThreadPool.QueueUserWorkItem(HandleClient, client);
                }
                catch
                {
                    Thread.Sleep(50);
                }
            }
        }

        private static void HandleClient(object state)
        {
            var client = (Socket)state;
            try
            {
                using (client)
                {
                    client.ReceiveTimeout = 10000;
                    client.SendTimeout = 30000;
                    client.NoDelay = true;
                    NetworkStream stream = new NetworkStream(client, false);

                    string method;
                    string path;
                    if (!ReadRequest(stream, out method, out path)) return;

                    if (path == "/api/version")
                    {
                        WriteJson(stream, "200 OK", VersionJson());
                    }
                    else if (path == "/api/drives")
                    {
                        WriteJson(stream, "200 OK", DrivesJson());
                    }
                    else if (path == "/api/update/check")
                    {
                        WriteJson(stream, "200 OK", CheckUpdateJson());
                    }
                    else if (path == "/api/update/install" && method == "POST")
                    {
                        HandleInstall(stream);
                    }
                    else if (path.StartsWith("/api/scan", StringComparison.Ordinal))
                    {
                        HandleScan(stream, path);
                    }
                    else if (path.StartsWith("/api/tree", StringComparison.Ordinal))
                    {
                        HandleTree(stream, path);
                    }
                    else if (path.StartsWith("/api/delete", StringComparison.Ordinal) && method == "POST")
                    {
                        HandleDelete(stream, path);
                    }
                    else if (path.StartsWith("/api/find", StringComparison.Ordinal))
                    {
                        HandleFind(stream, path);
                    }
                    else if (path.StartsWith("/api/open", StringComparison.Ordinal))
                    {
                        HandleOpen(stream, path);
                    }
                    else if (path.StartsWith("/api/restore", StringComparison.Ordinal))
                    {
                        HandleRestore(stream, path);
                    }
                    else if (path.StartsWith("/api/dupes/start", StringComparison.Ordinal) && method == "POST")
                    {
                        HandleDupesStart(stream, path);
                    }
                    else if (path == "/api/dupes/progress")
                    {
                        WriteJson(stream, "200 OK", DupesProgressJson());
                    }
                    else if (path == "/api/dupes/result")
                    {
                        WriteJson(stream, "200 OK", DupesResultJson());
                    }
                    else if (path == "/api/dupes/cancel" && method == "POST")
                    {
                        HandleDupesCancel(stream);
                    }
                    else if (path.StartsWith("/api/dupes/delete", StringComparison.Ordinal) && method == "POST")
                    {
                        HandleDupesDelete(stream, path);
                    }
                    else if (path == "/api/elevate" && method == "POST")
                    {
                        HandleElevate(stream);
                    }
                    else if (path == "/api/temp")
                    {
                        WriteJson(stream, "200 OK", TempJson());
                    }
                    else if (path == "/api/temp/clean" && method == "POST")
                    {
                        WriteJson(stream, "200 OK", CleanTempJson());
                    }
                    else if (path.StartsWith("/api/", StringComparison.Ordinal))
                    {
                        WriteJson(stream, "404 Not Found", "{\"error\":\"Not found\"}");
                    }
                    else
                    {
                        WriteStatic(stream, path);
                    }
                }
            }
            catch
            {
            }
        }

        private static bool ReadRequest(NetworkStream stream, out string method, out string path)
        {
            method = null;
            path = null;
            var buffer = new byte[8192];
            var text = new StringBuilder();
            int total = 0;

            while (total < buffer.Length)
            {
                int read = stream.Read(buffer, total, buffer.Length - total);
                if (read <= 0) break;
                total += read;
                text.Append(Encoding.ASCII.GetString(buffer, total - read, read));
                if (text.ToString().IndexOf("\r\n\r\n", StringComparison.Ordinal) >= 0) break;
            }

            string request = text.ToString();
            int lineEnd = request.IndexOf("\r\n", StringComparison.Ordinal);
            if (lineEnd <= 0) return false;

            string[] parts = request.Substring(0, lineEnd).Split(' ');
            if (parts.Length < 2) return false;

            method = parts[0].ToUpperInvariant();
            path = parts[1];
            int query = path.IndexOf('?');
            if (query >= 0)
            {
                // Keep the query for the endpoints that read it.
                if (!path.StartsWith("/api/scan", StringComparison.Ordinal)
                    && !path.StartsWith("/api/tree", StringComparison.Ordinal)
                    && !path.StartsWith("/api/find", StringComparison.Ordinal)
                    && !path.StartsWith("/api/open", StringComparison.Ordinal)
                    && !path.StartsWith("/api/restore", StringComparison.Ordinal)
                    && !path.StartsWith("/api/dupes", StringComparison.Ordinal)
                    && !path.StartsWith("/api/delete", StringComparison.Ordinal))
                {
                    path = path.Substring(0, query);
                }
            }
            return true;
        }

        private static void WriteJson(NetworkStream stream, string status, string json)
        {
            byte[] body = Encoding.UTF8.GetBytes(json);
            WriteHead(stream, status, "application/json; charset=utf-8", body.Length);
            stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        private static void WriteHead(NetworkStream stream, string status, string contentType, long length)
        {
            var head = new StringBuilder();
            head.Append("HTTP/1.1 ").Append(status).Append("\r\n");
            head.Append("Content-Type: ").Append(contentType).Append("\r\n");
            if (length >= 0) head.Append("Content-Length: ").Append(length).Append("\r\n");
            head.Append("Cache-Control: no-store\r\n");
            head.Append("X-Content-Type-Options: nosniff\r\n");
            head.Append("Connection: close\r\n\r\n");
            byte[] bytes = Encoding.ASCII.GetBytes(head.ToString());
            stream.Write(bytes, 0, bytes.Length);
        }

        private static void WriteStatic(NetworkStream stream, string path)
        {
            string name;
            string type;
            if (path == "/" || path == "/index.html") { name = "index.html"; type = "text/html; charset=utf-8"; }
            else if (path == "/app.js") { name = "app.js"; type = "text/javascript; charset=utf-8"; }
            else if (path == "/style.css") { name = "style.css"; type = "text/css; charset=utf-8"; }
            else
            {
                byte[] missing = Encoding.UTF8.GetBytes("Not found");
                WriteHead(stream, "404 Not Found", "text/plain; charset=utf-8", missing.Length);
                stream.Write(missing, 0, missing.Length);
                return;
            }

            byte[] body = ReadResource(name);
            if (body == null)
            {
                byte[] missing = Encoding.UTF8.GetBytes("Not found");
                WriteHead(stream, "404 Not Found", "text/plain; charset=utf-8", missing.Length);
                stream.Write(missing, 0, missing.Length);
                return;
            }

            WriteHead(stream, "200 OK", type, body.Length);
            stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        private static byte[] ReadResource(string name)
        {
            // Next to the exe while developing, embedded in the shipped single file.
            try
            {
                string local = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "public", name);
                if (File.Exists(local)) return File.ReadAllBytes(local);
            }
            catch
            {
            }

            try
            {
                Stream resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
                if (resource == null) return null;
                using (resource)
                using (var memory = new MemoryStream())
                {
                    resource.CopyTo(memory);
                    return memory.ToArray();
                }
            }
            catch
            {
                return null;
            }
        }

        /* ------------------------------------------------------------- drives -- */

        private static readonly object DriveGate = new object();
        private static List<DriveInfoRec> _drives;
        private static DateTime _drivesAt = DateTime.MinValue;

        private static List<DriveInfoRec> GetDrives()
        {
            lock (DriveGate)
            {
                if (_drives != null && (DateTime.UtcNow - _drivesAt).TotalSeconds < 30) return _drives;

                var list = new List<DriveInfoRec>();
                try
                {
                    foreach (DriveInfo drive in DriveInfo.GetDrives())
                    {
                        try
                        {
                            if (!drive.IsReady) continue;
                            long total = drive.TotalSize;
                            if (total <= 0) continue;
                            string label = drive.VolumeLabel;
                            list.Add(new DriveInfoRec
                            {
                                Id = drive.Name.Substring(0, 2),
                                Label = string.IsNullOrEmpty(label) ? "Local Disk" : label,
                                Total = total,
                                Free = drive.AvailableFreeSpace,
                            });
                        }
                        catch
                        {
                        }
                    }
                }
                catch
                {
                }

                list.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
                _drives = list;
                _drivesAt = DateTime.UtcNow;
                return list;
            }
        }

        private static string DrivesJson()
        {
            var json = new StringBuilder();
            json.Append("{\"drives\":[");
            List<DriveInfoRec> drives = GetDrives();
            for (int i = 0; i < drives.Count; i++)
            {
                if (i > 0) json.Append(',');
                DriveInfoRec d = drives[i];
                json.Append("{\"id\":\"").Append(Esc(d.Id)).Append("\",\"label\":\"").Append(Esc(d.Label))
                    .Append("\",\"total\":").Append(d.Total).Append(",\"free\":").Append(d.Free).Append('}');
            }
            json.Append("]}");
            return json.ToString();
        }

        /* --------------------------------------------------------------- scan -- */

        private const uint FileAttributeDirectory = 0x10;
        private const uint FileAttributeReparsePoint = 0x400;
        private const int ErrorNoMoreFiles = 18;
        private static readonly IntPtr InvalidHandle = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct Win32FindData
        {
            public uint FileAttributes;
            public uint CreationLow;
            public uint CreationHigh;
            public uint AccessLow;
            public uint AccessHigh;
            public uint WriteLow;
            public uint WriteHigh;
            public uint SizeHigh;
            public uint SizeLow;
            public uint Reserved0;
            public uint Reserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string FileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
            public string AlternateFileName;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstFileW(string pattern, out Win32FindData data);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr FindFirstFileExW(string pattern, int infoLevel, out Win32FindData data, int searchOp, IntPtr searchFilter, int extraFlags);

        /// <summary>
        /// Basic-info enumeration with large reads: fewer round trips per folder than FindFirstFileW.
        /// Falls back when the volume/server does not support it.
        /// </summary>
        private static IntPtr OpenFind(string pattern, out Win32FindData data)
        {
            IntPtr handle = FindFirstFileExW(pattern, 1 /* FindExInfoBasic */, out data, 0 /* FindExSearchNameMatch */, IntPtr.Zero, 2 /* FIND_FIRST_EX_LARGE_FETCH */);
            if (handle == InvalidHandle || handle == IntPtr.Zero)
            {
                handle = FindFirstFileW(pattern, out data);
            }
            return handle;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool FindNextFileW(IntPtr handle, out Win32FindData data);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FindClose(IntPtr handle);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ShellFileOp
        {
            public IntPtr hwnd;
            public uint wFunc;
            [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
            [MarshalAs(UnmanagedType.LPWStr)] public string pTo;
            public ushort fFlags;
            [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpszProgressTitle;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHFileOperation(ref ShellFileOp operation);

        private const uint FoDelete = 3;
        private const ushort FofSilent = 0x0004;
        private const ushort FofNoConfirmation = 0x0010;
        private const ushort FofAllowUndo = 0x0040;
        private const ushort FofNoConfirmMkDir = 0x0200;
        private const ushort FofNoErrorUi = 0x0400;

        private struct FileHit
        {
            public string Name;
            public long Size;
            public int Parent;
        }
        /* ------------------------------------------------------------------ ntfs -- */

        private static bool IsElevated()
        {
            try
            {
                using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
                {
                    var principal = new System.Security.Principal.WindowsPrincipal(identity);
                    return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Reads the NTFS master file table straight off the volume: one sequential read instead of
        /// the directory-by-directory walk. The volume handle needs Administrator, which is the whole
        /// reason the app offers an admin mode.
        /// </summary>
        private static class Ntfs
        {
            private const uint GenericRead = 0x80000000;
            private const uint ShareAll = 0x00000007;
            private const uint OpenExisting = 3;
            private const uint IoctlVolumeData = 0x00090064;
            private const uint IoctlFileRecord = 0x00090068;

            private const int BytesPerSector = 512;

            public static readonly bool DebugMft = Environment.GetEnvironmentVariable("DISKSORT_MFT_DEBUG") == "1";

            private static readonly object ParseGate = new object();
            private static long parsedRecords;
            private static long shortDirs;
            private static long parsedHits;
            private static long parsedNamed;


            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(
                string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle handle, uint code,
                byte[] input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool ReadFile(Microsoft.Win32.SafeHandles.SafeFileHandle handle, byte[] buffer,
                int count, out int read, IntPtr overlapped);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool SetFilePointerEx(Microsoft.Win32.SafeHandles.SafeFileHandle handle,
                long distance, out long position, uint method);

            public struct DirRaw
            {
                public long Record;
                public long Parent;
                public string Name;
            }

            public struct FileRaw
            {
                public long Parent;
                public string Name;
                public long Size;
            }

            /// <summary>
            /// A record fragment. Heavily fragmented files keep $FILE_NAME or $DATA in extension records,
            /// so those pieces are collected here and merged back onto their base record.
            /// </summary>
            public struct ExtRaw
            {
                public long Base;
                public long Parent;
                public string Name;
                public long Size;
                public bool Directory;
                public bool FromBase;
            }

            /// <summary>
            /// Fills the directory and file lists from $MFT. Returns null on success. The progress callback
            /// receives the running totals (files, file bytes, folder records) parsed so far.
            /// </summary>
            public static string Read(string drive, List<DirRaw> dirs, List<FileRaw> files, out long totalSize, Action<long, long, long> progress)
            {
                totalSize = 0;
                parsedRecords = 0;
                parsedHits = 0;
                parsedNamed = 0;
                // NTFS_VOLUME_DATA_BUFFER is 96 bytes; a smaller output buffer makes the ioctl fail.
                byte[] volumeData = new byte[96];
                int returned;

                using (var volume = CreateFileW(@"\\.\" + drive.TrimEnd('\\'), GenericRead, ShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero))
                {
                    if (volume == null || volume.IsInvalid)
                    {
                        int code = Marshal.GetLastWin32Error();
                        return code == 5 ? "needs administrator rights" : "could not open the volume (error " + code + ")";
                    }

                    if (!DeviceIoControl(volume, IoctlVolumeData, null, 0, volumeData, volumeData.Length, out returned, IntPtr.Zero))
                        return "could not read the volume layout (error " + Marshal.GetLastWin32Error() + ")";

                    uint cluster = BitConverter.ToUInt32(volumeData, 44);
                    uint recordSize = BitConverter.ToUInt32(volumeData, 48);
                    long mftValid = BitConverter.ToInt64(volumeData, 56);
                    if (cluster == 0 || recordSize < 512 || recordSize > 4096 || mftValid <= 0)
                        return "unsupported volume";

                    byte[] recordZero = GetRecord(volume, 0, (int)recordSize);
                    if (recordZero == null) return "could not read the MFT header";

                    long declared;
                    List<long[]> runs = Runlist(recordZero, (int)recordSize, cluster, out declared);
                    if (runs.Count == 0) return "the MFT layout could not be parsed";

                    int size = (int)recordSize;
                    int chunkBytes = 16 * 1024 * 1024;
                    if (DebugMft) Log("MFT: cluster=" + cluster + " record=" + recordSize + " valid=" + mftValid + " runs=" + runs.Count + " first=" + runs[0][0] + "/" + runs[0][1]);

                    // Cut the MFT into chunks, then let several lanes read and parse them at the same time.
                    var chunks = new List<long[]>();
                    long remaining = mftValid;
                    foreach (long[] run in runs)
                    {
                        long offset = run[0] * cluster;
                        long left = Math.Min(run[1] * cluster, remaining);
                        while (left > 0)
                        {
                            int take = (int)Math.Min((long)chunkBytes, left);
                            take -= take % size;
                            if (take <= 0) break;
                            chunks.Add(new long[] { offset, take });
                            offset += take;
                            left -= take;
                            remaining -= take;
                        }
                        if (remaining <= 0) break;
                    }

                    int lanes = Math.Min(6, Math.Max(1, Environment.ProcessorCount / 2));
                    var laneDirs = new List<DirRaw>[lanes];
                    var laneFiles = new List<FileRaw>[lanes];
                    var laneFrags = new List<ExtRaw>[lanes];
                    var progressBytes = new long[1];
                    var liveFiles = new long[1];
                    var liveBytes = new long[1];
                    var liveDirs = new long[1];

                    Parallel.For(0, lanes, lane =>
                    {
                        var localDirs = new List<DirRaw>(65536);
                        var localFiles = new List<FileRaw>(262144);
                        var localFrags = new List<ExtRaw>();
                        var buffer = new byte[chunkBytes];

                        using (var reader = CreateFileW(@"\\.\" + drive.TrimEnd('\\'), GenericRead, ShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero))
                        {
                            if (reader == null || reader.IsInvalid) return;

                            for (int i = lane; i < chunks.Count; i += lanes)
                            {
                                long position;
                                if (!SetFilePointerEx(reader, chunks[i][0], out position, 0)) continue;

                                int read;
                                if (!ReadFile(reader, buffer, (int)chunks[i][1], out read, IntPtr.Zero) || read <= 0)
                                {
                                    if (DebugMft) Log("MFT: read failed at " + chunks[i][0] + " error " + Marshal.GetLastWin32Error());
                                    continue;
                                }

                                int records = read / size;
                                int filesBefore = localFiles.Count;
                                int dirsBefore = localDirs.Count;
                                for (int r = 0; r < records; r++) ParseOne(buffer, r * size, size, localDirs, localFiles, localFrags);
                                Interlocked.Add(ref progressBytes[0], read);

                                if (progress != null)
                                {
                                    long added = 0;
                                    for (int f = filesBefore; f < localFiles.Count; f++) added += localFiles[f].Size;
                                    progress(
                                        Interlocked.Add(ref liveFiles[0], localFiles.Count - filesBefore),
                                        Interlocked.Add(ref liveBytes[0], added),
                                        Interlocked.Add(ref liveDirs[0], localDirs.Count - dirsBefore));
                                }
                            }
                        }

                        laneDirs[lane] = localDirs;
                        laneFiles[lane] = localFiles;
                        laneFrags[lane] = localFrags;
                    });

                    for (int lane = 0; lane < lanes; lane++)
                    {
                        if (laneDirs[lane] != null)
                        {
                            dirs.AddRange(laneDirs[lane]);
                            files.AddRange(laneFiles[lane]);
                        }
                    }

                    // Records whose $FILE_NAME or $DATA sat in extension records were kept as fragments;
                    // merge them onto the base record so big fragmented files are not lost from the totals.
                    var merged = new Dictionary<long, ExtRaw>();
                    for (int lane = 0; lane < lanes; lane++)
                    {
                        List<ExtRaw> list = laneFrags[lane];
                        if (list == null) continue;

                        for (int i = 0; i < list.Count; i++)
                        {
                            ExtRaw frag = list[i];
                            ExtRaw agg;
                            if (!merged.TryGetValue(frag.Base, out agg))
                            {
                                merged[frag.Base] = frag;
                                continue;
                            }

                            if (agg.Name == null && frag.Name != null)
                            {
                                agg.Name = frag.Name;
                                agg.Parent = frag.Parent;
                            }
                            if (frag.Size > agg.Size) agg.Size = frag.Size;
                            agg.Directory |= frag.Directory;
                            agg.FromBase |= frag.FromBase;
                            merged[frag.Base] = agg;
                        }
                    }

                    int recovered = 0;
                    foreach (ExtRaw agg in merged.Values)
                    {
                        // Only records the first pass could not finish are rebuilt here; whole records are already in.
                        if (!agg.FromBase || agg.Name == null || agg.Parent < 0) continue;
                        if (agg.Name == "$BadClus") continue;

                        if (agg.Directory)
                        {
                            dirs.Add(new DirRaw { Record = agg.Base, Parent = agg.Parent, Name = agg.Name });
                        }
                        else if (agg.Size > 0)
                        {
                            files.Add(new FileRaw { Parent = agg.Parent, Name = agg.Name, Size = agg.Size });
                        }
                        else continue;

                        recovered++;
                    }
                    if (DebugMft) Log("MFT: recovered " + recovered + " records from extension fragments");

                    totalSize = Interlocked.Read(ref progressBytes[0]);
                }

                Log("MFT: parsed " + parsedRecords + " records, " + parsedHits + " FILE signatures, " + parsedNamed + " named, dirs " + dirs.Count + ", files " + files.Count);
                return dirs.Count > 0 ? null : "the MFT held no records";
            }

            private static byte[] GetRecord(Microsoft.Win32.SafeHandles.SafeFileHandle volume, long reference, int recordSize)
            {
                var input = new byte[8];
                BitConverter.GetBytes(reference).CopyTo(input, 0);
                var output = new byte[recordSize + 128];
                int returned;
                if (!DeviceIoControl(volume, IoctlFileRecord, input, input.Length, output, output.Length, out returned, IntPtr.Zero))
                    return null;

                for (int i = 0; i + 4 < Math.Min(returned, 64); i++)
                {
                    if (output[i] != 'F' || output[i + 1] != 'I' || output[i + 2] != 'L' || output[i + 3] != 'E') continue;
                    if (i + recordSize > returned) return null;

                    var record = new byte[recordSize];
                    Buffer.BlockCopy(output, i, record, 0, recordSize);
                    return record;
                }

                return null;
            }

            private static List<long[]> Runlist(byte[] record, int recordSize, uint cluster, out long declared)
            {
                declared = 0;
                var runs = new List<long[]>();
                ApplyFixups(record, 0, recordSize);

                int start = BitConverter.ToUInt16(record, 0x14);
                int p = start;
                while (p + 8 <= recordSize)
                {
                    uint type = BitConverter.ToUInt32(record, p);
                    if (type == 0xFFFFFFFF) break;

                    int length = BitConverter.ToInt32(record, p + 4);
                    if (length <= 0 || p + length > recordSize) break;

                    bool nonResident = record[p + 8] != 0;
                    if (type == 0x80 && nonResident)
                    {
                        long dataSize = BitConverter.ToInt64(record, p + 0x30);
                        if (dataSize > declared) declared = dataSize;

                        int runOffset = BitConverter.ToUInt16(record, p + 0x20);
                        DecodeRuns(record, p + runOffset, p + length, runs);
                    }

                    p += length;
                }

                return runs;
            }

            private static void DecodeRuns(byte[] buffer, int offset, int end, List<long[]> runs)
            {
                long lcn = 0;
                int p = offset;

                while (p < end)
                {
                    byte header = buffer[p++];
                    if (header == 0) break;

                    int lengthSize = header & 0x0F;
                    int offsetSize = header >> 4;
                    if (lengthSize == 0 || p + lengthSize + offsetSize > end) break;

                    long length = 0;
                    for (int i = 0; i < lengthSize; i++) length |= (long)buffer[p++] << (8 * i);

                    long delta = 0;
                    for (int i = 0; i < offsetSize; i++) delta |= (long)buffer[p++] << (8 * i);
                    if (offsetSize > 0 && (delta & (1L << (offsetSize * 8 - 1))) != 0)
                    {
                        delta |= -1L << (offsetSize * 8);
                    }

                    if (delta != 0) lcn += delta;
                    if (length > 0 && delta != 0) runs.Add(new[] { lcn, length });
                }
            }

            private static void ParseOne(byte[] buffer, int offset, int recordSize, List<DirRaw> dirs, List<FileRaw> files, List<ExtRaw> frags)
            {
                {
                    if (buffer[offset] != 'F' || buffer[offset + 1] != 'I' || buffer[offset + 2] != 'L' || buffer[offset + 3] != 'E') return;
                    if (DebugMft) Interlocked.Increment(ref parsedHits);

                    ApplyFixups(buffer, offset, recordSize);

                    int flags = BitConverter.ToUInt16(buffer, offset + 0x16);
                    if ((flags & 1) == 0) return;

                    long record = (uint)BitConverter.ToInt32(buffer, offset + 0x2C);
                    // Extension records point at the record that owns the file's name and $DATA header.
                    long baseRef = BitConverter.ToInt64(buffer, offset + 0x20) & 0x0000FFFFFFFFFFFFL;
                    long parent = -1;
                    string name = null;
                    int nameValueOffset = -1;
                    bool dosName = false;
                    long size = 0;
                    bool directory = (flags & 0x0002) != 0;
                    bool hasData = false;

                    int p = offset + BitConverter.ToUInt16(buffer, offset + 0x14);
                    int end = offset + recordSize;
                    while (p + 8 <= end)
                    {
                        uint type = BitConverter.ToUInt32(buffer, p);
                        if (type == 0xFFFFFFFF) break;

                        int attributeLength = BitConverter.ToInt32(buffer, p + 4);
                        if (attributeLength <= 0 || p + attributeLength > end) break;
                        bool nonResident = buffer[p + 8] != 0;
                        int valueOffset = p + BitConverter.ToUInt16(buffer, p + 0x14);

                        if (type == 0x30 && !nonResident && valueOffset + 66 <= p + attributeLength)
                        {
                            int nameLength = buffer[valueOffset + 64];
                            int nameSpace = buffer[valueOffset + 65];
                            if (nameLength > 0 && valueOffset + 66 + nameLength * 2 <= p + attributeLength)
                            {
                                // Namespace 2 is the old 8.3 name; taken only when there is nothing better.
                                if (name == null || (dosName && nameSpace != 2))
                                {
                                    parent = BitConverter.ToInt64(buffer, valueOffset) & 0x0000FFFFFFFFFFFFL;
                                    name = Encoding.Unicode.GetString(buffer, valueOffset + 66, nameLength * 2);
                                    nameValueOffset = valueOffset;
                                    dosName = nameSpace == 2;
                                }
                            }
                        }
                        else if (type == 0x80 && buffer[p + 9] == 0)
                        {
                            // Unnamed $DATA only: named streams (Zone.Identifier and friends) are not the file's size.
                            hasData = true;
                            size = nonResident ? BitConverter.ToInt64(buffer, p + 0x30) : BitConverter.ToInt32(buffer, p + 0x10);
                        }

                        p += attributeLength;
                    }

                    if (DebugMft && size >= 1073741824L)
                    {
                        Log("MFT huge rec=" + record + " base=" + baseRef + " flags=" + flags + " dir=" + directory +
                            " hasData=" + hasData + " name=" + (name ?? "(none)") + " size=" + size);
                    }
                    if (baseRef != 0)
                    {
                        // An extension record: its name and data size belong to the base record.
                        if (name != null || size > 0)
                        {
                            frags.Add(new ExtRaw { Base = baseRef, Parent = parent, Name = name, Size = size, Directory = directory });
                        }
                        return;
                    }

                    // A record can stand on its own only with a name and its own $DATA (or a folder).
                    // Otherwise its other half lives in extension records and the pair is merged later.
                    if (name == null || (!directory && !hasData))
                    {
                        if (size > 0 || directory || name != null)
                        {
                            frags.Add(new ExtRaw
                            {
                                Base = record,
                                Parent = parent,
                                Name = name,
                                Size = size,
                                Directory = directory,
                                FromBase = true,
                            });
                        }
                        return;
                    }
                    if (parent < 0) return;
                    // $BadClus describes the whole volume as one sparse file; every other tool ignores it.
                    if (name == "$BadClus") return;
                    if (DebugMft) Interlocked.Increment(ref parsedNamed);
                    if (DebugMft && directory && name.Length == 1 && Interlocked.Increment(ref shortDirs) <= 8)
                    {
                        var hex = new StringBuilder();
                        int from = nameValueOffset + 56;
                        for (int i = from; i < Math.Min(end, from + 40); i++) hex.Append(buffer[i].ToString("x2"));
                        Log("MFT short dir rec=" + record + " parent=" + parent + " flags=" + flags + " len=" + name.Length +
                            " name=" + name + " attrEnd=" + (end - offset) + " bytes=" + hex);
                    }
                    Interlocked.Increment(ref parsedRecords);
                    if (directory) dirs.Add(new DirRaw { Record = record, Parent = parent, Name = name });
                    else files.Add(new FileRaw { Parent = parent, Name = name, Size = size });
                }
            }

            private static void ApplyFixups(byte[] buffer, int offset, int recordSize)
            {
                int usaOffset = BitConverter.ToUInt16(buffer, offset + 4);
                int usaCount = BitConverter.ToUInt16(buffer, offset + 6);
                if (usaCount <= 0 || usaOffset + usaCount * 2 > recordSize) return;

                for (int i = 1; i < usaCount; i++)
                {
                    int position = offset + i * BytesPerSector - 2;
                    int source = offset + usaOffset + i * 2;
                    if (source + 1 >= offset + recordSize) break;
                    buffer[position] = buffer[source];
                    buffer[position + 1] = buffer[source + 1];
                }
            }
        }

        private sealed class ScanSession
        {
            private const int IndexLimit = 4000000;

            private readonly DriveInfoRec _drive;
            private readonly Stopwatch _clock = Stopwatch.StartNew();
            private readonly object _gate = new object();
            private readonly object _heapGate = new object();
            private readonly Queue<PendingDir> _queue = new Queue<PendingDir>();
            private readonly HashSet<string> _seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            private readonly List<FileRec> _heap = new List<FileRec>(TopN + 1);
            private volatile int _heapCount;
            private long _heapFloor;
            private readonly List<DirEntry> _nodes = new List<DirEntry>(4096);
            private readonly object _treeGate = new object();
            private readonly List<FileHit> _index = new List<FileHit>();
            private readonly object _indexGate = new object();

            /// <summary>Every scanned file (name, size, folder) so search does not need a second walk.</summary>
            public FileHit[] Index;

            public int RootId;
            public string RootPath;

            public List<DirEntry> Nodes { get { return _nodes; } }

            private int _active;
            private long _files;
            private long _bytes;
            private long _directories;
            private long _errors;
            private long _symlinks;

            public volatile bool Cancelled;
            public volatile bool Finished;
            public string Result;

            public ScanSession(DriveInfoRec drive)
            {
                _drive = drive;
            }

            public long Files { get { return Interlocked.Read(ref _files); } }
            public long Bytes { get { return Interlocked.Read(ref _bytes); } }
            public long Directories { get { return Interlocked.Read(ref _directories); } }
            public long Errors { get { return Interlocked.Read(ref _errors); } }
            public long Symlinks { get { return Interlocked.Read(ref _symlinks); } }
            public long ElapsedMs { get { return _cachedElapsed >= 0 ? _cachedElapsed : _clock.ElapsedMilliseconds; } }

            /// <summary>"mft" when the scan used the master file table, "walk" otherwise.</summary>
            public string Mode = "walk";

            private bool TryMftScan()
            {
                var dirs = new List<Ntfs.DirRaw>(262144);
                var files = new List<Ntfs.FileRaw>(2097152);
                var clock = Stopwatch.StartNew();
                long parsed;
                string error = Ntfs.Read(_drive.Id, dirs, files, out parsed, delegate(long parsedFiles, long parsedBytes, long parsedDirs)
                {
                    // The MFT read is nearly the whole scan, so publish what has been parsed instead of
                    // leaving the window on zero until the tree is built.
                    Interlocked.Exchange(ref _files, parsedFiles);
                    Interlocked.Exchange(ref _bytes, parsedBytes);
                    Interlocked.Exchange(ref _directories, parsedDirs);
                });
                Log("MFT read took " + clock.ElapsedMilliseconds + " ms");
                if (error != null)
                {
                    Log("Fast scan unavailable: " + error);
                    return false;
                }

                long totalBytes = 0;
                for (int i = 0; i < files.Count; i++) totalBytes += files[i].Size;

                long used = Math.Max(0, _drive.Total - _drive.Free);
                if (Ntfs.DebugMft)
                {
                    var biggest = new List<Ntfs.FileRaw>(files);
                    biggest.Sort((a, b) => b.Size.CompareTo(a.Size));
                    for (int i = 0; i < 8 && i < biggest.Count; i++)
                        Log("MFT big " + biggest[i].Name + " = " + biggest[i].Size);
                    long hugeSum = 0;
                    int hugeCount = 0;
                    for (int i = 0; i < files.Count; i++)
                    {
                        if (files[i].Size < 4294967296L) continue;
                        hugeSum += files[i].Size;
                        hugeCount++;
                    }
                    Log("MFT over 4 GB: " + hugeCount + " files, " + hugeSum + " bytes");
                }

                if (files.Count < 1000 || used <= 0 || totalBytes < used * 0.5 || totalBytes > used * 1.6)
                {
                    Log("Fast scan skipped: " + files.Count + " files, " + totalBytes + " bytes against " + used + " used");
                    return false;
                }

                clock.Restart();
                // Record number -> folder id, as a flat array: a dictionary lookup per file is measurably slower.
                long maxRecord = 5;
                for (int i = 0; i < dirs.Count; i++) if (dirs[i].Record > maxRecord) maxRecord = dirs[i].Record;
                for (int i = 0; i < files.Count; i++) if (files[i].Parent > maxRecord) maxRecord = files[i].Parent;
                var map = new int[maxRecord + 1];
                for (int i = 0; i < map.Length; i++) map[i] = -1;

                RootId = AddNode(RootPath, -1);
                map[5] = RootId;

                for (int i = 0; i < dirs.Count; i++)
                {
                    if (dirs[i].Record == 5) continue;
                    int id = _nodes.Count;
                    _nodes.Add(new DirEntry { Name = dirs[i].Name, Parent = -1, FirstChild = -1, LastChild = -1, NextSibling = -1 });
                    map[dirs[i].Record] = id;
                }

                int next = 1;
                for (int i = 0; i < dirs.Count; i++)
                {
                    if (dirs[i].Record == 5) continue;
                    long dirParent = dirs[i].Parent;
                    int parentId = dirParent >= 0 && dirParent < map.Length && map[dirParent] >= 0 ? map[dirParent] : RootId;
                    AttachNode(next++, parentId);
                }

                var index = new List<FileHit>(files.Count);
                for (int i = 0; i < files.Count; i++)
                {
                    long parentRef = files[i].Parent;
                    int parentId = parentRef >= 0 && parentRef < map.Length && map[parentRef] >= 0 ? map[parentRef] : RootId;
                    index.Add(new FileHit { Name = files[i].Name, Size = files[i].Size, Parent = parentId });

                    DirEntry parent = _nodes[parentId];
                    parent.DirectSize += files[i].Size;
                    parent.DirectFiles++;
                    _nodes[parentId] = parent;
                }

                for (int i = 0; i < _nodes.Count; i++)
                {
                    DirEntry node = _nodes[i];
                    node.Size += node.DirectSize;
                    _nodes[i] = node;
                }

                var depth = new int[_nodes.Count];
                for (int i = 0; i < _nodes.Count; i++) depth[i] = DepthOf(i, depth);

                var order = new int[_nodes.Count];
                for (int i = 0; i < order.Length; i++) order[i] = i;
                Array.Sort(order, (a, b) => depth[b].CompareTo(depth[a]));

                for (int i = 0; i < order.Length; i++)
                {
                    int id = order[i];
                    if (id == RootId) continue;
                    DirEntry node = _nodes[id];
                    DirEntry parent = _nodes[node.Parent];
                    parent.Size += node.Size;
                    _nodes[node.Parent] = parent;
                }

                // Only the biggest files matter, so keep a small heap instead of sorting every file.
                int topCount = Math.Min(TopN, index.Count);
                var top = new int[topCount];
                int filled = 0;
                for (int i = 0; i < index.Count; i++)
                {
                    if (filled < topCount)
                    {
                        top[filled] = i;
                        int child = filled++;
                        while (child > 0)
                        {
                            int up = (child - 1) / 2;
                            if (index[top[up]].Size <= index[top[child]].Size) break;
                            int swap = top[up];
                            top[up] = top[child];
                            top[child] = swap;
                            child = up;
                        }
                    }
                    else if (index[i].Size > index[top[0]].Size)
                    {
                        top[0] = i;
                        int down = 0;
                        while (true)
                        {
                            int left = down * 2 + 1;
                            int right = left + 1;
                            int small = down;
                            if (left < topCount && index[top[left]].Size < index[top[small]].Size) small = left;
                            if (right < topCount && index[top[right]].Size < index[top[small]].Size) small = right;
                            if (small == down) break;
                            int swap = top[down];
                            top[down] = top[small];
                            top[small] = swap;
                            down = small;
                        }
                    }
                }

                for (int i = 0; i < filled; i++)
                {
                    FileHit hit = index[top[i]];
                    _heap.Add(new FileRec
                    {
                        Name = hit.Name,
                        Path = JoinPath(BuildPath(hit.Parent), hit.Name),
                        Size = hit.Size,
                        Mtime = 0,
                    });
                }
                _heap.Sort((a, b) => b.Size.CompareTo(a.Size));
                _heapCount = _heap.Count;

                if (Ntfs.DebugMft)
                {
                    for (int child = _nodes[RootId].FirstChild; child >= 0; child = _nodes[child].NextSibling)
                        Log("MFT dir " + _nodes[child].Name + " = " + _nodes[child].Size);
                    for (int i = 0; i < _heap.Count && i < 8; i++)
                        Log("MFT top " + _heap[i].Path + " = " + _heap[i].Size);
                }

                lock (_indexGate) _index.AddRange(index);
                Interlocked.Exchange(ref _files, files.Count);
                Interlocked.Exchange(ref _bytes, totalBytes);
                Interlocked.Exchange(ref _directories, _nodes.Count);
                Mode = "mft";
                Log("Fast scan read " + files.Count + " files and " + _nodes.Count + " folders from the MFT in " + clock.ElapsedMilliseconds + " ms of tree work");
                return true;
            }

            private void AttachNode(int id, int parentId)
            {
                DirEntry node = _nodes[id];
                node.Parent = parentId;
                _nodes[id] = node;

                DirEntry parent = _nodes[parentId];
                if (parent.LastChild >= 0)
                {
                    DirEntry last = _nodes[parent.LastChild];
                    last.NextSibling = id;
                    _nodes[parent.LastChild] = last;
                }
                else
                {
                    parent.FirstChild = id;
                }
                parent.LastChild = id;
                parent.ChildCount++;
                _nodes[parentId] = parent;
            }

            private int DepthOf(int id, int[] depth)
            {
                int current = id;
                int steps = 0;
                int guard = 0;
                while (current >= 0 && current < _nodes.Count && guard++ < 4096)
                {
                    if (depth[current] > 0)
                    {
                        steps += depth[current];
                        break;
                    }
                    current = _nodes[current].Parent;
                    steps++;
                }
                depth[id] = steps;
                return steps;
            }

            private long _cachedElapsed = -1;
            private long _finishedAt;

            public void Run()
            {
                try
                {
                    string root = _drive.Id + "\\";
                    RootPath = root;

                    bool fast = false;
                    if (IsElevated())
                    {
                        try
                        {
                            fast = TryMftScan();
                        }
                        catch (Exception error)
                        {
                            Log("Fast scan failed, falling back to the walk: " + error.Message);
                            fast = false;
                        }
                    }

                    if (!fast)
                    {
                        Mode = "walk";
                        // A failed MFT attempt may have published partial counts; the walk starts from zero.
                        Interlocked.Exchange(ref _files, 0);
                        Interlocked.Exchange(ref _bytes, 0);
                        Interlocked.Exchange(ref _directories, 0);
                        RootId = AddNode(root, -1);
                        Enqueue(RootId, root);

                        var workers = new Thread[WorkerCount];
                        for (int i = 0; i < workers.Length; i++)
                        {
                            workers[i] = new Thread(Work);
                            workers[i].IsBackground = true;
                            workers[i].Start();
                        }
                        for (int i = 0; i < workers.Length; i++) workers[i].Join();

                        Rollup();
                    }

                    lock (_indexGate)
                    {
                        Index = _index.ToArray();
                        _index.Clear();
                        _index.TrimExcess();
                    }
                    lock (SessionGate)
                    {
                        _lastTree = this;
                    }

                    List<FileRec> files;
                    lock (_heapGate)
                    {
                        _heap.Sort((a, b) => b.Size.CompareTo(a.Size));
                        files = new List<FileRec>(_heap);
                    }

                    _finishedAt = UnixNow();
                    Result = BuildResult(files);

                    // Keep the scan on disk so the next launch has the tree without walking the drive.
                    var saver = new Thread(CacheSave);
                    saver.Start();
                }
                catch (Exception error)
                {
                    Result = "{\"type\":\"error\",\"message\":\"" + Esc(error.Message) + "\"}";
                }
                finally
                {
                    // Each scan allocates a fresh file index; hand the old one back instead of holding the heap.
                    GC.Collect();
                    Finished = true;
                }
            }

            private void Work()
            {
                PendingDir item;
                while (!Cancelled && TryTake(out item))
                {
                    try
                    {
                        Enumerate(item);
                    }
                    catch
                    {
                        Interlocked.Increment(ref _errors);
                    }
                    Finish();
                }
            }

            private void Enqueue(int id, string path)
            {
                lock (_gate)
                {
                    _queue.Enqueue(new PendingDir { Id = id, Path = path });
                    Monitor.PulseAll(_gate);
                }
            }

            private bool TryTake(out PendingDir item)
            {
                lock (_gate)
                {
                    while (true)
                    {
                        if (Cancelled)
                        {
                            item = default(PendingDir);
                            return false;
                        }
                        if (_queue.Count > 0)
                        {
                            item = _queue.Dequeue();
                            _active++;
                            return true;
                        }
                        if (_active == 0)
                        {
                            item = default(PendingDir);
                            return false;
                        }
                        Monitor.Wait(_gate, 20);
                    }
                }
            }

            private int AddNode(string name, int parentId)
            {
                lock (_treeGate)
                {
                    int id = _nodes.Count;
                    _nodes.Add(new DirEntry
                    {
                        Name = name,
                        Parent = parentId,
                        FirstChild = -1,
                        LastChild = -1,
                        NextSibling = -1,
                    });
                    if (parentId >= 0)
                    {
                        DirEntry parent = _nodes[parentId];
                        if (parent.ChildCount == 0)
                        {
                            parent.FirstChild = id;
                        }
                        else
                        {
                            DirEntry last = _nodes[parent.LastChild];
                            last.NextSibling = id;
                            _nodes[parent.LastChild] = last;
                        }
                        parent.LastChild = id;
                        parent.ChildCount = parent.ChildCount + 1;
                        _nodes[parentId] = parent;
                    }
                    return id;
                }
            }

            public string PathOf(int id)
            {
                lock (_treeGate)
                {
                    return BuildPath(id);
                }
            }

            private string BuildPath(int id)
            {
                var parts = new List<string>();
                int current = id;
                while (current >= 0 && current < _nodes.Count)
                {
                    parts.Add(_nodes[current].Name);
                    current = _nodes[current].Parent;
                }
                parts.Reverse();

                var path = new StringBuilder(260);
                for (int i = 0; i < parts.Count; i++)
                {
                    if (i > 0 && path.Length > 0 && path[path.Length - 1] != '\\') path.Append('\\');
                    path.Append(parts[i]);
                }
                return path.ToString();
            }

            public bool TryGetPath(int id, out string path)
            {
                lock (_treeGate)
                {
                    path = null;
                    if (id < 0 || id >= _nodes.Count) return false;
                    path = BuildPath(id);
                    return true;
                }
            }

            public bool TryRemoveFolder(int id, out long size)
            {
                lock (_treeGate)
                {
                    size = 0;
                    if (id <= 0 || id >= _nodes.Count) return false;
                    DirEntry node = _nodes[id];
                    if (node.Deleted) return false;
                    size = node.Size;

                    node.Deleted = true;
                    node.Size = 0;
                    _nodes[id] = node;

                    int parentId = node.Parent;
                    if (parentId < 0) return false;

                    DirEntry parent = _nodes[parentId];
                    int previous = -1;
                    for (int child = parent.FirstChild; child >= 0; child = _nodes[child].NextSibling)
                    {
                        if (child != id)
                        {
                            previous = child;
                            continue;
                        }

                        if (previous < 0)
                        {
                            parent.FirstChild = _nodes[child].NextSibling;
                        }
                        else
                        {
                            DirEntry before = _nodes[previous];
                            before.NextSibling = _nodes[child].NextSibling;
                            _nodes[previous] = before;
                        }
                        break;
                    }

                    if (parent.ChildCount > 0) parent.ChildCount = parent.ChildCount - 1;
                    parent.Size = Math.Max(0, parent.Size - size);
                    _nodes[parentId] = parent;
                    SubtractFromAncestors(parent.Parent, size);
                    return true;
                }
            }

            public void RemoveFile(int parentId, long size)
            {
                lock (_treeGate)
                {
                    if (parentId < 0 || parentId >= _nodes.Count) return;
                    DirEntry parent = _nodes[parentId];
                    parent.DirectSize = Math.Max(0, parent.DirectSize - size);
                    parent.DirectFiles = Math.Max(0, parent.DirectFiles - 1);
                    parent.Size = Math.Max(0, parent.Size - size);
                    _nodes[parentId] = parent;
                    SubtractFromAncestors(parent.Parent, size);
                }
            }

            private void SubtractFromAncestors(int id, long size)
            {
                while (id >= 0 && id < _nodes.Count)
                {
                    DirEntry ancestor = _nodes[id];
                    ancestor.Size = Math.Max(0, ancestor.Size - size);
                    _nodes[id] = ancestor;
                    id = ancestor.Parent;
                }
            }

            private void Rollup()
            {
                // Children always get a higher id than their parent, so one reverse pass totals the tree.
                for (int i = _nodes.Count - 1; i > 0; i--)
                {
                    DirEntry child = _nodes[i];
                    DirEntry parent = _nodes[child.Parent];
                    parent.Size += child.Size;
                    _nodes[child.Parent] = parent;
                }
            }

            private void Finish()
            {
                lock (_gate)
                {
                    _active--;
                    Monitor.PulseAll(_gate);
                }
            }

            private void Enumerate(PendingDir item)
            {
                string dir = item.Path;
                string key = dir.Length > 3 ? dir.TrimEnd('\\') : dir;
                lock (_seen)
                {
                    if (!_seen.Add(key)) return;
                }

                string pattern = dir.EndsWith("\\", StringComparison.Ordinal) ? dir + "*" : dir + "\\*";
                Win32FindData data;
                IntPtr handle = OpenFind(pattern, out data);
                if (handle == InvalidHandle || handle == IntPtr.Zero)
                {
                    Interlocked.Increment(ref _errors);
                    return;
                }

                Interlocked.Increment(ref _directories);
                bool prefixed = dir.EndsWith("\\", StringComparison.Ordinal);
                long directSize = 0;
                int directFiles = 0;
                var hits = new List<FileHit>(16);

                try
                {
                    do
                    {
                        if (Cancelled) return;
                        string name = data.FileName;
                        if (name == "." || name == "..") continue;

                        uint attributes = data.FileAttributes;
                        if ((attributes & FileAttributeReparsePoint) != 0)
                        {
                            Interlocked.Increment(ref _symlinks);
                            continue;
                        }

                        string full = prefixed ? dir + name : dir + "\\" + name;
                        if ((attributes & FileAttributeDirectory) != 0)
                        {
                            int childId = AddNode(name, item.Id);
                            Enqueue(childId, full);
                        }
                        else
                        {
                            long size = ((long)data.SizeHigh << 32) | data.SizeLow;
                            Interlocked.Increment(ref _files);
                            Interlocked.Add(ref _bytes, size);
                            directSize += size;
                            directFiles++;
                            hits.Add(new FileHit { Name = name, Size = size, Parent = item.Id });
                            Offer(new FileRec
                            {
                                Name = name,
                                Path = full,
                                Size = size,
                                Mtime = FileTimeToUnix(data.WriteHigh, data.WriteLow),
                            });
                        }
                    }
                    while (FindNextFileW(handle, out data));

                    int error = Marshal.GetLastWin32Error();
                    if (error != 0 && error != ErrorNoMoreFiles) Interlocked.Increment(ref _errors);
                }
                finally
                {
                    FindClose(handle);
                    lock (_treeGate)
                    {
                        DirEntry entry = _nodes[item.Id];
                        entry.DirectSize += directSize;
                        entry.DirectFiles += directFiles;
                        entry.Size += directSize;
                        _nodes[item.Id] = entry;
                    }
                    if (hits.Count > 0 && !Cancelled)
                    {
                        lock (_indexGate)
                        {
                            if (_index.Count + hits.Count <= IndexLimit) _index.AddRange(hits);
                        }
                    }
                }
            }

            private static long FileTimeToUnix(uint high, uint low)
            {
                long ticks = ((long)high << 32) | low;
                if (ticks == 0) return 0;
                return ticks / 10000L - 11644473600000L;
            }

            private void Offer(FileRec rec)
            {
                // Once the heap is full, most files are smaller than its smallest entry: reject them
                // without touching the lock that every walker would otherwise fight over per file.
                if (_heapCount >= TopN && rec.Size <= Interlocked.Read(ref _heapFloor)) return;

                lock (_heapGate)
                {
                    if (_heap.Count < TopN)
                    {
                        _heap.Add(rec);
                        SiftUp(_heap.Count - 1);
                    }
                    else if (rec.Size > _heap[0].Size)
                    {
                        _heap[0] = rec;
                        SiftDown(0);
                    }

                    _heapCount = _heap.Count;
                    if (_heap.Count >= TopN) Interlocked.Exchange(ref _heapFloor, _heap[0].Size);
                }
            }

            private void SiftUp(int index)
            {
                while (index > 0)
                {
                    int parent = (index - 1) >> 1;
                    if (_heap[parent].Size <= _heap[index].Size) return;
                    FileRec swap = _heap[parent];
                    _heap[parent] = _heap[index];
                    _heap[index] = swap;
                    index = parent;
                }
            }

            private void SiftDown(int index)
            {
                int count = _heap.Count;
                while (true)
                {
                    int smallest = index;
                    int left = index * 2 + 1;
                    int right = left + 1;
                    if (left < count && _heap[left].Size < _heap[smallest].Size) smallest = left;
                    if (right < count && _heap[right].Size < _heap[smallest].Size) smallest = right;
                    if (smallest == index) return;
                    FileRec swap = _heap[smallest];
                    _heap[smallest] = _heap[index];
                    _heap[index] = swap;
                    index = smallest;
                }
            }

            public string ProgressJson()
            {
                var json = new StringBuilder(120);
                json.Append("{\"type\":\"progress\",\"files\":").Append(Files)
                    .Append(",\"bytes\":").Append(Bytes)
                    .Append(",\"dirs\":").Append(Directories)
                    .Append(",\"errors\":").Append(Errors)
                    .Append(",\"ms\":").Append(ElapsedMs).Append('}');
                return json.ToString();
            }

            private void CacheSave()
            {
                try
                {
                    SaveCache();
                    Log("Saved the scan for " + _drive.Id + " to disk");
                }
                catch (Exception error)
                {
                    Log("Could not save the scan cache: " + error.Message);
                }
            }

            public void SaveCache()
            {
                string path = CachePath(_drive.Id);
                string temp = path + ".tmp";
                Directory.CreateDirectory(Path.GetDirectoryName(path));

                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                using (var writer = new BinaryWriter(stream, Encoding.UTF8))
                {
                    writer.Write(CacheMagic);
                    writer.Write(CacheVersion);
                    writer.Write(_drive.Id);
                    writer.Write(_drive.Label ?? string.Empty);
                    writer.Write(_drive.Total);
                    writer.Write(_drive.Free);
                    writer.Write(RootId);
                    writer.Write(RootPath ?? string.Empty);
                    writer.Write(_finishedAt);
                    writer.Write(Interlocked.Read(ref _files));
                    writer.Write(Interlocked.Read(ref _bytes));
                    writer.Write(Interlocked.Read(ref _directories));
                    writer.Write(Interlocked.Read(ref _errors));
                    writer.Write(Interlocked.Read(ref _symlinks));
                    writer.Write(ElapsedMs);

                    lock (_treeGate)
                    {
                        writer.Write(_nodes.Count);
                        for (int i = 0; i < _nodes.Count; i++)
                        {
                            DirEntry node = _nodes[i];
                            writer.Write(node.Name ?? string.Empty);
                            writer.Write(node.Parent);
                            writer.Write(node.FirstChild);
                            writer.Write(node.LastChild);
                            writer.Write(node.NextSibling);
                            writer.Write(node.ChildCount);
                            writer.Write(node.Size);
                            writer.Write(node.DirectSize);
                            writer.Write(node.DirectFiles);
                        }
                    }

                    FileRec[] top;
                    lock (_heapGate) top = _heap.ToArray();
                    writer.Write(top.Length);
                    for (int i = 0; i < top.Length; i++)
                    {
                        writer.Write(top[i].Name ?? string.Empty);
                        writer.Write(top[i].Path ?? string.Empty);
                        writer.Write(top[i].Size);
                        writer.Write(top[i].Mtime);
                    }

                    FileHit[] index = Index ?? new FileHit[0];
                    writer.Write(index.Length);
                    for (int i = 0; i < index.Length; i++)
                    {
                        writer.Write(index[i].Name);
                        writer.Write(index[i].Size);
                        writer.Write(index[i].Parent);
                    }
                }

                if (File.Exists(path)) File.Delete(path);
                File.Move(temp, path);
            }

            public static ScanSession Restore(string driveId)
            {
                string path = CachePath(driveId);
                if (!File.Exists(path)) return null;

                try
                {
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
                    using (var reader = new BinaryReader(stream, Encoding.UTF8))
                    {
                        if (reader.ReadInt32() != CacheMagic || reader.ReadInt32() != CacheVersion) return null;

                        var drive = new DriveInfoRec
                        {
                            Id = reader.ReadString(),
                            Label = reader.ReadString(),
                            Total = reader.ReadInt64(),
                            Free = reader.ReadInt64(),
                        };
                        if (!string.Equals(drive.Id, driveId, StringComparison.OrdinalIgnoreCase)) return null;

                        var session = new ScanSession(drive);
                        session.RootId = reader.ReadInt32();
                        session.RootPath = reader.ReadString();
                        session._finishedAt = reader.ReadInt64();
                        session._files = reader.ReadInt64();
                        session._bytes = reader.ReadInt64();
                        session._directories = reader.ReadInt64();
                        session._errors = reader.ReadInt64();
                        session._symlinks = reader.ReadInt64();
                        session._cachedElapsed = reader.ReadInt64();

                        int count = reader.ReadInt32();
                        for (int i = 0; i < count; i++)
                        {
                            session._nodes.Add(new DirEntry
                            {
                                Name = reader.ReadString(),
                                Parent = reader.ReadInt32(),
                                FirstChild = reader.ReadInt32(),
                                LastChild = reader.ReadInt32(),
                                NextSibling = reader.ReadInt32(),
                                ChildCount = reader.ReadInt32(),
                                Size = reader.ReadInt64(),
                                DirectSize = reader.ReadInt64(),
                                DirectFiles = reader.ReadInt32(),
                            });
                        }

                        int topCount = reader.ReadInt32();
                        session._heap.Capacity = Math.Max(0, topCount);
                        for (int i = 0; i < topCount; i++)
                        {
                            session._heap.Add(new FileRec
                            {
                                Name = reader.ReadString(),
                                Path = reader.ReadString(),
                                Size = reader.ReadInt64(),
                                Mtime = reader.ReadInt64(),
                            });
                        }
                        session._heapCount = topCount;

                        int indexCount = reader.ReadInt32();
                        var index = new FileHit[indexCount];
                        for (int i = 0; i < indexCount; i++)
                        {
                            index[i] = new FileHit
                            {
                                Name = reader.ReadString(),
                                Size = reader.ReadInt64(),
                                Parent = reader.ReadInt32(),
                            };
                        }
                        session.Index = index;
                        session.Finished = true;
                        return session;
                    }
                }
                catch (Exception error)
                {
                    Log("Could not read the saved scan: " + error.Message);
                    return null;
                }
            }

            public void RefreshDrive(DriveInfoRec live)
            {
                _drive.Label = live.Label;
                _drive.Total = live.Total;
                _drive.Free = live.Free;
            }

            public string CachedResultJson()
            {
                List<FileRec> files;
                lock (_heapGate) files = new List<FileRec>(_heap);
                files.Sort((a, b) => b.Size.CompareTo(a.Size));
                return BuildResult(files);
            }

            private string BuildResult(List<FileRec> files)
            {
                var json = new StringBuilder(1024 * 1024);
                json.Append("{\"type\":\"done\",\"result\":{\"drive\":{\"id\":\"").Append(Esc(_drive.Id))
                    .Append("\",\"label\":\"").Append(Esc(_drive.Label))
                    .Append("\",\"total\":").Append(_drive.Total)
                    .Append(",\"free\":").Append(_drive.Free)
                    .Append("},\"root\":{\"id\":").Append(RootId)
                    .Append(",\"name\":\"").Append(Esc(RootPath))
                    .Append("\",\"size\":").Append(_nodes[RootId].Size)
                    .Append(",\"directSize\":").Append(_nodes[RootId].DirectSize)
                    .Append(",\"directCount\":").Append(_nodes[RootId].DirectFiles)
                    .Append(",\"childCount\":").Append(_nodes[RootId].ChildCount)
                    .Append("},\"files\":[");

                for (int i = 0; i < files.Count; i++)
                {
                    FileRec file = files[i];
                    if (i > 0) json.Append(',');
                    json.Append("{\"name\":\"").Append(Esc(file.Name))
                        .Append("\",\"path\":\"").Append(Esc(file.Path))
                        .Append("\",\"size\":").Append(file.Size)
                        .Append(",\"mtime\":").Append(file.Mtime).Append('}');
                }

                json.Append("],\"totalFiles\":").Append(Files)
                    .Append(",\"totalBytes\":").Append(Bytes)
                    .Append(",\"directories\":").Append(Directories)
                    .Append(",\"errors\":").Append(Errors)
                    .Append(",\"symlinks\":").Append(Symlinks)
                    .Append(",\"durationMs\":").Append(ElapsedMs)
                    .Append(",\"mode\":\"").Append(Mode).Append('"')
                    .Append(",\"finishedAt\":").Append(_finishedAt)
                    .Append("}}");
                return json.ToString();
            }
        }

        private static long UnixNow()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
        }

        private static void HandleScan(NetworkStream stream, string path)
        {
            string id = QueryValue(path, "drive");
            DriveInfoRec drive = GetDrives().Find(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
            if (drive == null)
            {
                WriteJson(stream, "400 Bad Request", "{\"error\":\"Unknown drive\"}");
                return;
            }

            WriteHead(stream, "200 OK", "application/x-ndjson; charset=utf-8", -1);

            // The duplicate check reads whole files; make it stand aside so this scan keeps its speed.
            _scanActive = true;

            var session = new ScanSession(drive);
            var runner = new Thread(session.Run);
            runner.IsBackground = true;
            runner.Start();

            try
            {
                while (!session.Finished)
                {
                    Thread.Sleep(120);
                    if (session.Finished) break;
                    if (!TryWriteLine(stream, session.ProgressJson()))
                    {
                        session.Cancelled = true;
                        break;
                    }
                }

                if (session.Finished && !session.Cancelled && session.Result != null)
                {
                    TryWriteLine(stream, session.Result);
                }
            }
            finally
            {
                _scanActive = false;
            }

            try
            {
                stream.Flush();
            }
            catch
            {
            }
        }

        /* ----------------------------------------------------------------- risk -- */

        private const int RiskNone = 0;
        private const int RiskGame = 1;
        private const int RiskSystem = 2;

        private static readonly string[] ProtectedRoots =
        {
            "windows", "windows.old", "program files", "program files (x86)", "programdata", "users",
            "recovery", "system volume information", "$recycle.bin", "boot", "efi",
        };

        private static readonly string[] CriticalFiles =
        {
            "pagefile.sys", "hiberfil.sys", "swapfile.sys", "bootmgr", "bootnxt", "ntldr", "boot.ini",
            "bcd", "winload.exe", "winresume.exe", "ntdetect.com", "ntoskrnl.exe", "hal.dll",
            "kernel32.dll", "user32.dll", "explorer.exe", "ntfs.sys", "win32k.sys", "csrss.exe",
            "winlogon.exe", "lsass.exe", "services.exe", "smss.exe", "shell32.dll", "config.sys",
        };

        private static readonly string[] GameArchives =
        {
            "pak", "ucas", "utoc", "pkg", "vpk", "bsa", "ba2", "ipk", "assets", "bundle", "uasset",
            "umap", "unity3d", "pk3", "pk4", "mpq", "rpf", "esm", "esp", "wad", "forge", "pck",
        };

        private static readonly string[] GameRoots =
        {
            "\\steamapps\\", "\\epic games\\", "\\riot games\\", "\\riot client\\", "\\xboxgames\\",
            "\\gog games\\", "\\gog galaxy\\", "\\battle.net\\", "\\ubisoft\\", "\\ea games\\",
            "\\origin games\\", "\\rockstar games\\", "\\minecraft",
        };

        private static string RiskName(int risk)
        {
            if (risk == RiskSystem) return "system";
            if (risk == RiskGame) return "game";
            return "";
        }

        private static bool IsDriveRootChild(string path, out string name)
        {
            name = null;
            int colon = path.IndexOf(':');
            if (colon < 0 || path.Length <= colon + 2) return false;
            string tail = path.Substring(colon + 1).Trim('\\');
            if (tail.Length == 0 || tail.IndexOf('\\') >= 0) return false;
            name = tail;
            return true;
        }

        private static bool InGameLibrary(string path)
        {
            // Match library folders themselves as well as everything inside them.
            string padded = path.EndsWith("\\", StringComparison.Ordinal) ? path : path + "\\";
            foreach (string marker in GameRoots)
            {
                if (padded.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        private static void FolderRisk(string path, out int risk, out string why)
        {
            risk = RiskNone;
            why = "";

            string name;
            if (IsDriveRootChild(path, out name))
            {
                foreach (string protectedName in ProtectedRoots)
                {
                    if (!string.Equals(name, protectedName, StringComparison.OrdinalIgnoreCase)) continue;
                    risk = RiskSystem;
                    why = "Windows keeps its own files in this folder";
                    return;
                }
            }

            if (InGameLibrary(path))
            {
                risk = RiskGame;
                why = "Part of an installed game library";
            }
        }

        private static void FileRisk(string path, string name, out int risk, out string why)
        {
            risk = RiskNone;
            why = "";

            foreach (string critical in CriticalFiles)
            {
                if (!string.Equals(name, critical, StringComparison.OrdinalIgnoreCase)) continue;
                risk = RiskSystem;
                why = "Windows needs this file to start or run";
                return;
            }

            int dot = name.LastIndexOf('.');
            if (dot <= 0) return;
            string extension = name.Substring(dot + 1);
            foreach (string archive in GameArchives)
            {
                if (!string.Equals(extension, archive, StringComparison.OrdinalIgnoreCase)) continue;
                risk = RiskGame;
                why = InGameLibrary(path) ? "Game data used by an installed game" : "Game archive file";
                return;
            }
        }

        /* --------------------------------------------------------------- folders -- */

        private static void HandleTree(NetworkStream stream, string path)
        {
            ScanSession session = _lastTree;
            if (session == null)
            {
                WriteJson(stream, "409 Conflict", "{\"error\":\"Scan a drive first\"}");
                return;
            }

            int id = session.RootId;
            int requested;
            if (int.TryParse(QueryValue(path, "parent"), out requested)) id = requested;
            WriteJson(stream, "200 OK", TreeJson(session, id));
        }

        private static string TreeJson(ScanSession session, int id)
        {
            List<DirEntry> nodes = session.Nodes;
            if (id < 0 || id >= nodes.Count)
            {
                return "{\"error\":\"Unknown folder\"}";
            }

            DirEntry node = nodes[id];
            var children = new List<int>(Math.Min(node.ChildCount, ChildLimit));
            for (int child = node.FirstChild; child >= 0; child = nodes[child].NextSibling) children.Add(child);
            children.Sort((a, b) => nodes[b].Size.CompareTo(nodes[a].Size));
            if (children.Count > ChildLimit) children.RemoveRange(ChildLimit, children.Count - ChildLimit);

            var json = new StringBuilder(16384);
            json.Append("{\"id\":").Append(id)
                .Append(",\"name\":\"").Append(Esc(node.Name))
                .Append("\",\"size\":").Append(node.Size)
                .Append(",\"directSize\":").Append(node.DirectSize)
                .Append(",\"directCount\":").Append(node.DirectFiles)
                .Append(",\"childCount\":").Append(node.ChildCount)
                .Append(",\"children\":[");

            for (int i = 0; i < children.Count; i++)
            {
                int child = children[i];
                DirEntry entry = nodes[child];
                int risk;
                string why;
                FolderRisk(session.PathOf(child), out risk, out why);

                if (i > 0) json.Append(',');
                json.Append("{\"id\":").Append(child)
                    .Append(",\"name\":\"").Append(Esc(entry.Name))
                    .Append("\",\"size\":").Append(entry.Size)
                    .Append(",\"directSize\":").Append(entry.DirectSize)
                    .Append(",\"directCount\":").Append(entry.DirectFiles)
                    .Append(",\"childCount\":").Append(entry.ChildCount)
                    .Append(",\"risk\":\"").Append(RiskName(risk))
                    .Append("\",\"why\":\"").Append(Esc(why))
                    .Append("\"}");
            }

            json.Append("],\"files\":");
            AppendFiles(json, session.PathOf(id), FileLimit);
            json.Append('}');
            return json.ToString();
        }

        private static void AppendFiles(StringBuilder json, string dirPath, int limit)
        {
            var names = new List<string>();
            var sizes = new List<long>();

            string pattern = dirPath.EndsWith("\\", StringComparison.Ordinal) ? dirPath + "*" : dirPath + "\\*";
            Win32FindData data;
            IntPtr handle = OpenFind(pattern, out data);
            if (handle != InvalidHandle && handle != IntPtr.Zero)
            {
                try
                {
                    do
                    {
                        string name = data.FileName;
                        if (name == "." || name == "..") continue;
                        uint attributes = data.FileAttributes;
                        if ((attributes & FileAttributeDirectory) != 0) continue;
                        if ((attributes & FileAttributeReparsePoint) != 0) continue;
                        names.Add(name);
                        sizes.Add(((long)data.SizeHigh << 32) | data.SizeLow);
                    }
                    while (FindNextFileW(handle, out data));
                }
                finally
                {
                    FindClose(handle);
                }
            }

            var order = new List<int>(names.Count);
            for (int i = 0; i < names.Count; i++) order.Add(i);
            order.Sort((a, b) => sizes[b].CompareTo(sizes[a]));
            if (order.Count > limit) order.RemoveRange(limit, order.Count - limit);

            json.Append('[');
            for (int i = 0; i < order.Count; i++)
            {
                int index = order[i];
                int risk;
                string why;
                FileRisk(Path.Combine(dirPath, names[index]), names[index], out risk, out why);
                if (i > 0) json.Append(',');
                json.Append("{\"name\":\"").Append(Esc(names[index]))
                    .Append("\",\"size\":").Append(sizes[index])
                    .Append(",\"risk\":\"").Append(RiskName(risk))
                    .Append("\",\"why\":\"").Append(Esc(why))
                    .Append("\"}");
            }
            json.Append(']');
        }

        private static void HandleDelete(NetworkStream stream, string path)
        {
            ScanSession session = _lastTree;
            if (session == null)
            {
                WriteJson(stream, "409 Conflict", "{\"error\":\"Scan a drive first\"}");
                return;
            }

            string kind = QueryValue(path, "kind");
            bool recycle = QueryValue(path, "recycle") == "1";
            if (kind == "folder")
            {
                int id;
                if (!int.TryParse(QueryValue(path, "id"), out id) || id <= 0)
                {
                    WriteJson(stream, "400 Bad Request", "{\"error\":\"Unknown folder\"}");
                    return;
                }
                if (id == session.RootId)
                {
                    WriteJson(stream, "400 Bad Request", "{\"error\":\"That is the drive itself\"}");
                    return;
                }

                string folder;
                if (!session.TryGetPath(id, out folder) || !Directory.Exists(folder))
                {
                    WriteJson(stream, "404 Not Found", "{\"error\":\"That folder is already gone. Scan again.\"}");
                    return;
                }

                try
                {
                    if (recycle)
                    {
                        string problem = ShellDelete(folder);
                        if (problem != null) throw new IOException(problem);
                    }
                    else
                    {
                        Directory.Delete(folder, true);
                    }
                }
                catch (Exception error)
                {
                    WriteJson(stream, "500 Internal Server Error", "{\"error\":\"" + Esc(error.Message) + "\"}");
                    return;
                }

                long freed;
                session.TryRemoveFolder(id, out freed);
                WriteJson(stream, "200 OK", "{\"freed\":" + freed + ",\"kind\":\"folder\"}");
                return;
            }

            if (kind == "file")
            {
                int parent;
                string name = QueryValue(path, "name");
                if (!int.TryParse(QueryValue(path, "parent"), out parent) || string.IsNullOrEmpty(name)
                    || name.IndexOf('\\') >= 0 || name.IndexOf('/') >= 0 || name == "." || name == "..")
                {
                    WriteJson(stream, "400 Bad Request", "{\"error\":\"Unknown file\"}");
                    return;
                }

                string folder;
                if (!session.TryGetPath(parent, out folder))
                {
                    WriteJson(stream, "404 Not Found", "{\"error\":\"That folder is already gone. Scan again.\"}");
                    return;
                }

                string file = Path.Combine(folder, name);
                var info = new FileInfo(file);
                if (!info.Exists)
                {
                    WriteJson(stream, "404 Not Found", "{\"error\":\"That file is already gone. Scan again.\"}");
                    return;
                }

                long size = info.Length;
                try
                {
                    if (recycle)
                    {
                        string problem = ShellDelete(file);
                        if (problem != null) throw new IOException(problem);
                    }
                    else
                    {
                        File.SetAttributes(file, FileAttributes.Normal);
                        File.Delete(file);
                    }
                }
                catch (Exception error)
                {
                    WriteJson(stream, "500 Internal Server Error", "{\"error\":\"" + Esc(error.Message) + "\"}");
                    return;
                }

                session.RemoveFile(parent, size);
                WriteJson(stream, "200 OK", "{\"freed\":" + size + ",\"kind\":\"file\"}");
                return;
            }

            WriteJson(stream, "400 Bad Request", "{\"error\":\"Nothing to delete\"}");
        }

        /* ----------------------------------------------------------------- admin -- */

        private static void HandleElevate(NetworkStream stream)
        {
            if (IsElevated())
            {
                WriteJson(stream, "200 OK", "{\"restarted\":false,\"reason\":\"already elevated\"}");
                return;
            }

            try
            {
                var info = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location);
                info.UseShellExecute = true;
                info.Verb = "runas";
                info.Arguments = "--elevated";
                Process.Start(info);
            }
            catch (Exception error)
            {
                WriteJson(stream, "500 Internal Server Error", "{\"error\":\"" + Esc(error.Message) + "\"}");
                return;
            }

            WriteJson(stream, "200 OK", "{\"restarted\":true}");
            Thread.Sleep(400);
            Environment.Exit(0);
        }

        /* ------------------------------------------------------------------ temp -- */

        private sealed class TempLocation
        {
            public string Id;
            public string Label;
            public string Path;
        }

        private static List<TempLocation> TempLocations()
        {
            var list = new List<TempLocation>();
            string user = Path.GetTempPath().TrimEnd('\\');
            if (user.Length > 0) list.Add(new TempLocation { Id = "user", Label = "Your temp files", Path = user });

            string windows = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
            if (Directory.Exists(windows) && !string.Equals(windows.TrimEnd('\\'), user, StringComparison.OrdinalIgnoreCase))
            {
                list.Add(new TempLocation { Id = "windows", Label = "Windows temp", Path = windows });
            }

            return list;
        }

        private static string TempJson()
        {
            var json = new StringBuilder(1024);
            json.Append("{\"locations\":[");
            long total = 0;
            long totalFiles = 0;

            List<TempLocation> locations = TempLocations();
            for (int i = 0; i < locations.Count; i++)
            {
                long files;
                long size = MeasureFolder(locations[i].Path, out files);
                total += size;
                totalFiles += files;

                if (i > 0) json.Append(',');
                json.Append("{\"id\":\"").Append(locations[i].Id)
                    .Append("\",\"label\":\"").Append(Esc(locations[i].Label))
                    .Append("\",\"path\":\"").Append(Esc(locations[i].Path))
                    .Append("\",\"size\":").Append(size)
                    .Append(",\"files\":").Append(files).Append('}');
            }

            json.Append("],\"total\":").Append(total)
                .Append(",\"files\":").Append(totalFiles)
                .Append('}');
            return json.ToString();
        }

        private static long MeasureFolder(string folder, out long files)
        {
            long size = 0;
            files = 0;
            var pending = new Stack<string>();
            pending.Push(folder);

            while (pending.Count > 0)
            {
                string dir = pending.Pop();
                string pattern = dir.EndsWith("\\", StringComparison.Ordinal) ? dir + "*" : dir + "\\*";
                Win32FindData data;
                IntPtr handle = OpenFind(pattern, out data);
                if (handle == InvalidHandle || handle == IntPtr.Zero) continue;

                try
                {
                    do
                    {
                        string name = data.FileName;
                        if (name == "." || name == "..") continue;
                        uint attributes = data.FileAttributes;
                        if ((attributes & FileAttributeReparsePoint) != 0) continue;

                        if ((attributes & FileAttributeDirectory) != 0)
                        {
                            pending.Push(Path.Combine(dir, name));
                        }
                        else
                        {
                            size += ((long)data.SizeHigh << 32) | data.SizeLow;
                            files++;
                        }
                    }
                    while (FindNextFileW(handle, out data));
                }
                finally
                {
                    FindClose(handle);
                }
            }

            return size;
        }

        private static string CleanTempJson()
        {
            long freed = 0;
            int skipped = 0;

            foreach (TempLocation location in TempLocations())
            {
                if (!Directory.Exists(location.Path)) continue;
                freed += CleanFolder(location.Path, ref skipped);
            }

            Log("Cleaned temp folders: " + freed + " bytes freed, " + skipped + " items skipped");
            return "{\"freed\":" + freed + ",\"skipped\":" + skipped + "}";
        }

        private static long CleanFolder(string folder, ref int skipped)
        {
            long freed = 0;

            string[] files;
            try { files = Directory.GetFiles(folder); }
            catch { return 0; }

            foreach (string file in files)
            {
                try
                {
                    long size = new FileInfo(file).Length;
                    File.SetAttributes(file, FileAttributes.Normal);
                    File.Delete(file);
                    freed += size;
                }
                catch
                {
                    skipped++;
                }
            }

            string[] dirs;
            try { dirs = Directory.GetDirectories(folder); }
            catch { return freed; }

            foreach (string dir in dirs)
            {
                freed += CleanFolder(dir, ref skipped);
                try { Directory.Delete(dir, false); }
                catch { }
            }

            return freed;
        }

        /* --------------------------------------------------------------- restore -- */

        private static void HandleRestore(NetworkStream stream, string path)
        {
            string id = QueryValue(path, "drive");
            DriveInfoRec live = GetDrives().Find(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
            ScanSession session = live == null ? null : ScanSession.Restore(id);
            if (session == null)
            {
                WriteJson(stream, "404 Not Found", "{\"error\":\"No saved scan\"}");
                return;
            }

            session.RefreshDrive(live);
            lock (SessionGate)
            {
                _lastTree = session;
            }
            WriteJson(stream, "200 OK", session.CachedResultJson());
        }

        /* ------------------------------------------------------------------ open -- */

        private static void HandleOpen(NetworkStream stream, string path)
        {
            ScanSession session = _lastTree;
            if (session == null)
            {
                WriteJson(stream, "409 Conflict", "{\"error\":\"Scan a drive first\"}");
                return;
            }

            string target;
            bool isFile;
            if (!ResolveTarget(session, path, QueryValue(path, "kind"), out target, out isFile))
            {
                WriteJson(stream, "404 Not Found", "{\"error\":\"That item is gone. Scan again.\"}");
                return;
            }

            try
            {
                if (isFile) Process.Start("explorer.exe", "/select,\"" + target + "\"");
                else Process.Start("explorer.exe", "\"" + target + "\"");
            }
            catch (Exception error)
            {
                WriteJson(stream, "500 Internal Server Error", "{\"error\":\"" + Esc(error.Message) + "\"}");
                return;
            }

            WriteJson(stream, "200 OK", "{\"opened\":true}");
        }

        private static bool ResolveTarget(ScanSession session, string path, string kind, out string target, out bool isFile)
        {
            target = null;
            isFile = false;

            if (kind == "folder")
            {
                int id;
                if (!int.TryParse(QueryValue(path, "id"), out id) || !session.TryGetPath(id, out target)) return false;
                return Directory.Exists(target);
            }

            if (kind == "file")
            {
                int parent;
                string name = QueryValue(path, "name");
                if (!int.TryParse(QueryValue(path, "parent"), out parent) || string.IsNullOrEmpty(name)) return false;
                if (name.IndexOf('\\') >= 0 || name.IndexOf('/') >= 0 || name == "." || name == "..") return false;
                string folder;
                if (!session.TryGetPath(parent, out folder)) return false;
                target = Path.Combine(folder, name);
                isFile = File.Exists(target);
                return isFile;
            }

            if (kind == "path")
            {
                target = QueryValue(path, "path");
                if (string.IsNullOrEmpty(target)) return false;
                isFile = File.Exists(target);
                return isFile || Directory.Exists(target);
            }

            return false;
        }

        /* ---------------------------------------------------------------- search -- */

        /// <summary>Extension groups, in the order the file-type card lists them. First item is the slug.</summary>
        private static readonly string[][] TypeGroups =
        {
            new[] { "videos", "mp4", "mkv", "avi", "mov", "wmv", "webm", "m4v", "mpg", "mpeg", "bik", "usm" },
            new[] { "images", "png", "jpg", "jpeg", "gif", "bmp", "webp", "tif", "tiff", "psd", "dds", "ico" },
            new[] { "compressed", "zip", "rar", "7z", "tar", "gz", "iso", "cab", "pak", "ucas", "utoc", "vpk", "bsa" },
            new[] { "audio", "mp3", "wav", "flac", "ogg", "m4a", "aac", "wma", "bnk" },
            new[] { "apps", "exe", "dll", "sys", "msi", "appx", "node", "so", "lib" },
            new[] { "documents", "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "txt", "md", "csv", "epub" },
            new[] { "code", "js", "ts", "json", "py", "cs", "cpp", "h", "java", "xml", "yml", "db", "sqlite", "dat", "bin", "log" },
        };

        private static string ExtensionOf(string name)
        {
            int dot = name.LastIndexOf('.');
            if (dot < 0 || dot == name.Length - 1) return string.Empty;
            var buffer = new StringBuilder(name.Length - dot);
            for (int i = dot + 1; i < name.Length; i++) buffer.Append(char.ToLowerInvariant(name[i]));
            return buffer.ToString();
        }

        private static string CategoryOf(string name)
        {
            string extension = ExtensionOf(name);
            if (extension.Length > 0)
            {
                for (int g = 0; g < TypeGroups.Length; g++)
                {
                    string[] group = TypeGroups[g];
                    for (int i = 1; i < group.Length; i++)
                    {
                        if (group[i] == extension) return group[0];
                    }
                }
            }
            return "other";
        }

        private static void HandleFind(NetworkStream stream, string path)
        {
            ScanSession session = _lastTree;
            string query = QueryValue(path, "q").Trim();
            if (session == null || query.Length == 0)
            {
                WriteJson(stream, "200 OK", "{\"matches\":[],\"count\":0,\"total\":0}");
                return;
            }

            int limit = 200;
            int requested;
            if (int.TryParse(QueryValue(path, "limit"), out requested) && requested > 0 && requested <= 1000)
            {
                limit = requested;
            }
            WriteJson(stream, "200 OK", FindJson(session, query, limit));
        }

        private static string FindJson(ScanSession session, string query, int limit)
        {
            string text;
            List<string> extensions;
            string category;
            long minSize;
            long maxSize;
            ParseSearchQuery(query, out text, out extensions, out category, out minSize, out maxSize);

            var folderHits = new List<int>();
            var fileHits = new List<int>();
            long total = 0;
            int count = 0;

            bool folderSearch = text.Length > 0 && extensions.Count == 0 && category == null && minSize < 0 && maxSize < 0;
            List<DirEntry> nodes = session.Nodes;
            if (folderSearch)
            {
                for (int i = 0; i < nodes.Count; i++)
                {
                    if (nodes[i].Name.IndexOf(text, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    folderHits.Add(i);
                    total += nodes[i].Size;
                    count++;
                }
                folderHits.Sort((a, b) => nodes[b].Size.CompareTo(nodes[a].Size));
            }

            FileHit[] index = session.Index;
            if (index != null)
            {
                for (int i = 0; i < index.Length; i++)
                {
                    FileHit hit = index[i];
                    if (minSize >= 0 && hit.Size < minSize) continue;
                    if (maxSize >= 0 && hit.Size > maxSize) continue;
                    if (category != null && CategoryOf(hit.Name) != category) continue;
                    if (extensions.Count > 0 && !HasExtension(hit.Name, extensions)) continue;
                    if (text.Length > 0 && hit.Name.IndexOf(text, StringComparison.OrdinalIgnoreCase) < 0) continue;

                    fileHits.Add(i);
                    total += hit.Size;
                    count++;
                }
                fileHits.Sort((a, b) => index[b].Size.CompareTo(index[a].Size));
            }

            var json = new StringBuilder(8192);
            json.Append("{\"matches\":[");
            int emitted = 0;
            int f = 0;
            int i2 = 0;
            while (emitted < limit && (f < folderHits.Count || i2 < fileHits.Count))
            {
                bool takeFolder = i2 >= fileHits.Count
                    || (f < folderHits.Count && nodes[folderHits[f]].Size >= index[fileHits[i2]].Size);

                if (emitted > 0) json.Append(',');
                if (takeFolder)
                {
                    int id = folderHits[f++];
                    DirEntry node = nodes[id];
                    json.Append("{\"id\":").Append(id)
                        .Append(",\"isFile\":false,\"name\":\"").Append(Esc(node.Name))
                        .Append("\",\"path\":\"").Append(Esc(PathOf(nodes, id)))
                        .Append("\",\"size\":").Append(node.Size)
                        .Append(",\"childCount\":").Append(node.ChildCount)
                        .Append('}');
                }
                else
                {
                    int idx = fileHits[i2++];
                    FileHit hit = index[idx];
                    json.Append("{\"id\":-1,\"isFile\":true,\"name\":\"").Append(Esc(hit.Name))
                        .Append("\",\"path\":\"").Append(Esc(JoinPath(session.PathOf(hit.Parent), hit.Name)))
                        .Append("\",\"size\":").Append(hit.Size)
                        .Append(",\"parentId\":").Append(hit.Parent)
                        .Append(",\"childCount\":0")
                        .Append('}');
                }
                emitted++;
            }

            json.Append("],\"count\":").Append(count)
                .Append(",\"total\":").Append(total)
                .Append('}');
            return json.ToString();
        }

        private static string JoinPath(string folder, string name)
        {
            if (string.IsNullOrEmpty(folder)) return name;
            return folder.EndsWith("\\", StringComparison.Ordinal) ? folder + name : folder + "\\" + name;
        }

        private static bool HasExtension(string name, List<string> extensions)
        {
            string extension = ExtensionOf(name);
            if (extension.Length == 0) return false;
            for (int i = 0; i < extensions.Count; i++)
            {
                if (string.Equals(extensions[i], extension, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static void ParseSearchQuery(string query, out string text, out List<string> extensions, out string category, out long minSize, out long maxSize)
        {
            extensions = new List<string>();
            category = null;
            minSize = -1;
            maxSize = -1;
            var words = new StringBuilder();

            string[] tokens = query.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            for (int t = 0; t < tokens.Length; t++)
            {
                string token = tokens[t].Trim().Trim('"');
                string lower = token.ToLowerInvariant();

                if (lower.StartsWith("type:", StringComparison.Ordinal))
                {
                    category = lower.Substring(5);
                    if (category == "all") category = null;
                    else if (!IsKnownCategory(category)) category = "other";
                    continue;
                }
                if (lower.StartsWith("ext:", StringComparison.Ordinal))
                {
                    AddExtensions(extensions, lower.Substring(4));
                    continue;
                }
                if (lower.StartsWith("size:", StringComparison.Ordinal))
                {
                    ParseSize(lower.Substring(5), ref minSize, ref maxSize);
                    continue;
                }
                if (lower.StartsWith("*.", StringComparison.Ordinal))
                {
                    AddExtensions(extensions, lower.Substring(2));
                    continue;
                }
                if (lower.Length > 1 && lower[0] == '.' && lower.IndexOf('.', 1) < 0)
                {
                    AddExtensions(extensions, lower.Substring(1));
                    continue;
                }

                if (words.Length > 0) words.Append(' ');
                words.Append(token);
            }

            text = words.ToString();
        }

        private static bool IsKnownCategory(string slug)
        {
            for (int g = 0; g < TypeGroups.Length; g++)
            {
                if (TypeGroups[g][0] == slug) return true;
            }
            return slug == "other";
        }

        private static void AddExtensions(List<string> extensions, string list)
        {
            string[] parts = list.Split(',', ';', '|');
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i].Trim().TrimStart('*').TrimStart('.');
                if (part.Length == 0 || part.IndexOf(' ') >= 0) continue;
                if (!extensions.Contains(part)) extensions.Add(part);
            }
        }

        private static void ParseSize(string spec, ref long minSize, ref long maxSize)
        {
            if (spec.Length == 0) return;

            char op = spec[0];
            if (op == '>' || op == '<' || op == '=') spec = spec.Substring(1);
            else op = '>';

            int digits = 0;
            while (digits < spec.Length && (char.IsDigit(spec[digits]) || spec[digits] == '.')) digits++;
            double value;
            if (!double.TryParse(spec.Substring(0, digits), NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return;

            string unit = spec.Substring(digits).Trim().ToLowerInvariant();
            double scale = 1;
            if (unit.StartsWith("k", StringComparison.Ordinal)) scale = 1024;
            else if (unit.StartsWith("m", StringComparison.Ordinal)) scale = 1024d * 1024d;
            else if (unit.StartsWith("g", StringComparison.Ordinal)) scale = 1024d * 1024d * 1024d;
            else if (unit.StartsWith("t", StringComparison.Ordinal)) scale = 1024d * 1024d * 1024d * 1024d;

            long bytes = (long)(value * scale);
            if (op == '>') { minSize = bytes; maxSize = -1; }
            else if (op == '<') { maxSize = bytes; minSize = -1; }
            else { minSize = bytes; maxSize = bytes; }
        }

        /* ------------------------------------------------------------ duplicates -- */

        private const int DupePrefixBytes = 65536;
        private const int DupeBufferBytes = 1048576;

        private sealed class DupCopy
        {
            public string Path;
            public long Mtime;
            public int Risk;
            public string Why;
        }

        private sealed class DupGroup
        {
            public string Id;
            public long Size;
            public List<DupCopy> Copies = new List<DupCopy>();

            public long Reclaimable { get { return Size * Math.Max(0, Copies.Count - 1); } }
        }

        private sealed class DupEntry
        {
            public string Path;
            public long Size;
        }

        private sealed class DupesRun
        {
            public volatile bool Cancel;
            public volatile string State = "idle";
            public long Checked;
            public long Skipped;
            public long BytesRead;
            public long Candidates;
            public long ElapsedMs;
            public string Error = string.Empty;
            public string Drive = string.Empty;
            public long Min;
            public DateTime StartedAt = DateTime.UtcNow;
            public List<DupGroup> Groups = new List<DupGroup>();
            /// <summary>Results kept when a fresh run is cancelled, so they stay deletable.</summary>
            public List<DupGroup> PreviousGroups;
        }

        private static readonly object DupesGate = new object();
        private static volatile DupesRun _dupes;
        /// <summary>A scan is running; duplicate hashing waits so the scan keeps the disk.</summary>
        private static volatile bool _scanActive;

        private static bool WaitForScan(DupesRun run)
        {
            while (_scanActive && !run.Cancel) Thread.Sleep(50);
            return !run.Cancel;
        }

        private static void HandleDupesStart(NetworkStream stream, string path)
        {
            string drive = QueryValue(path, "drive");
            if (drive.Length == 0) drive = "C:";
            drive = drive.TrimEnd('\\');

            long min;
            if (!long.TryParse(QueryValue(path, "min"), out min) || min < 0) min = 1048576;

            var run = new DupesRun { State = "running", Drive = drive, Min = min, StartedAt = DateTime.UtcNow };
            lock (DupesGate)
            {
                if (_dupes != null && _dupes.State == "running")
                {
                    WriteJson(stream, "409 Conflict", "{\"error\":\"A duplicate check is already running\"}");
                    return;
                }
                if (_dupes != null && _dupes.Groups.Count > 0) run.PreviousGroups = _dupes.Groups;
                _dupes = run;
            }

            var thread = new Thread(delegate () { RunDupes(run); });
            thread.IsBackground = true;
            thread.Start();

            WriteJson(stream, "200 OK", "{\"started\":true,\"drive\":\"" + Esc(drive) + "\",\"min\":" + min + "}");
        }

        private static void HandleDupesCancel(NetworkStream stream)
        {
            DupesRun run = _dupes;
            if (run != null && run.State == "running") run.Cancel = true;
            WriteJson(stream, "200 OK", "{\"cancelling\":true}");
        }

        /// <summary>
        /// Groups the indexed files by size, samples the start, middle and end of every file whose
        /// size is shared, then fully hashes only the files whose samples match. Read-only throughout.
        /// </summary>
        private static void RunDupes(DupesRun run)
        {
            try
            {
                string root = run.Drive.EndsWith("\\", StringComparison.Ordinal) ? run.Drive : run.Drive + "\\";
                ScanSession session = _lastTree;
                bool indexed = session != null && session.Index != null &&
                    string.Equals(session.RootPath.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

                var entries = new List<DupEntry>();
                if (indexed) CollectIndexed(session, entries, run.Min, run);
                else CollectWalk(root, entries, run.Min, run);

                run.Candidates = entries.Count;
                if (run.Cancel) { FinishDupes(run, "cancelled", null); return; }
                if (entries.Count == 0) { FinishDupes(run, "done", new List<DupGroup>()); return; }

                var prefixes = new string[entries.Count];
                var options = new ParallelOptions();
                options.MaxDegreeOfParallelism = Math.Max(2, Math.Min(16, Environment.ProcessorCount));

                try
                {
                    Parallel.For(0, entries.Count, options, delegate (int i)
                    {
                        if (run.Cancel) return;
                        prefixes[i] = PrefixHash(entries[i], run);
                    });
                }
                catch (Exception error)
                {
                    Log("Duplicate prefix pass stopped: " + error.Message);
                }

                if (run.Cancel) { FinishDupes(run, "cancelled", null); return; }

                var byPrefix = new Dictionary<string, List<int>>(StringComparer.Ordinal);
                for (int i = 0; i < prefixes.Length; i++)
                {
                    if (prefixes[i] == null) continue;
                    List<int> bucket;
                    if (!byPrefix.TryGetValue(prefixes[i], out bucket))
                    {
                        bucket = new List<int>(2);
                        byPrefix[prefixes[i]] = bucket;
                    }
                    bucket.Add(i);
                }

                // One bucket at a time, biggest reclaimable first, so confirmed groups reach the page
                // while the rest of the drive is still being read instead of only at the very end.
                var buckets = new List<List<int>>();
                foreach (KeyValuePair<string, List<int>> pair in byPrefix)
                {
                    if (pair.Value.Count >= 2) buckets.Add(pair.Value);
                }
                byPrefix.Clear();

                buckets.Sort(delegate (List<int> a, List<int> b)
                {
                    long left = entries[a[0]].Size * (a.Count - 1);
                    long right = entries[b[0]].Size * (b.Count - 1);
                    return right.CompareTo(left);
                });

                int fullHashed = 0;
                try
                {
                    Parallel.For(0, buckets.Count, options, delegate (int b)
                    {
                        if (!WaitForScan(run)) return;
                        List<int> bucket = buckets[b];
                        var hashes = new string[bucket.Count];
                        for (int i = 0; i < bucket.Count; i++)
                        {
                            if (run.Cancel) return;
                            hashes[i] = FullHash(entries[bucket[i]], run);
                        }
                        Interlocked.Add(ref fullHashed, bucket.Count);

                        var byHash = new Dictionary<string, List<int>>(StringComparer.Ordinal);
                        for (int i = 0; i < hashes.Length; i++)
                        {
                            if (hashes[i] == null) continue;
                            List<int> same;
                            if (!byHash.TryGetValue(hashes[i], out same))
                            {
                                same = new List<int>(2);
                                byHash[hashes[i]] = same;
                            }
                            same.Add(bucket[i]);
                        }

                        var confirmed = new List<DupGroup>();
                        foreach (KeyValuePair<string, List<int>> pair in byHash)
                        {
                            if (pair.Value.Count < 2) continue;
                            var group = new DupGroup { Id = pair.Key, Size = entries[pair.Value[0]].Size };
                            for (int c = 0; c < pair.Value.Count; c++) group.Copies.Add(BuildCopy(entries[pair.Value[c]]));
                            group.Copies.Sort(delegate (DupCopy x, DupCopy y)
                            {
                                return string.Compare(x.Path, y.Path, StringComparison.OrdinalIgnoreCase);
                            });
                            confirmed.Add(group);
                        }

                        if (confirmed.Count == 0) return;
                        lock (DupesGate) { run.Groups.AddRange(confirmed); }
                    });
                }
                catch (Exception error)
                {
                    Log("Duplicate full pass stopped: " + error.Message);
                }

                if (run.Cancel) { FinishDupes(run, "cancelled", null); return; }

                var groups = new List<DupGroup>();
                lock (DupesGate) groups.AddRange(run.Groups);

                groups.Sort(delegate (DupGroup a, DupGroup b)
                {
                    int bySpace = b.Reclaimable.CompareTo(a.Reclaimable);
                    return bySpace != 0 ? bySpace : b.Size.CompareTo(a.Size);
                });

                Log("Duplicates: " + groups.Count + " groups from " + entries.Count + " files (" +
                    fullHashed + " fully hashed), " + Interlocked.Read(ref run.BytesRead) + " bytes read in " +
                    (long)(DateTime.UtcNow - run.StartedAt).TotalMilliseconds + " ms");
                FinishDupes(run, "done", groups);
            }
            catch (Exception error)
            {
                Log("Duplicate check failed: " + error.Message);
                run.Error = error.Message;
                FinishDupes(run, "error", null);
            }
        }

        private static void FinishDupes(DupesRun run, string state, List<DupGroup> groups)
        {
            run.ElapsedMs = (long)(DateTime.UtcNow - run.StartedAt).TotalMilliseconds;
            lock (DupesGate)
            {
                if (groups != null) run.Groups = groups;
                else if (run.PreviousGroups != null) run.Groups = run.PreviousGroups;
                run.State = state;
            }
        }

        private static string PrefixHash(DupEntry entry, DupesRun run)
        {
            try
            {
                if (!WaitForScan(run)) return null;

                var info = new FileInfo(entry.Path);
                if (!info.Exists) { Interlocked.Increment(ref run.Skipped); return null; }
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0) { Interlocked.Increment(ref run.Skipped); return null; }

                int chunk = (int)Math.Min(DupePrefixBytes, entry.Size);
                if (chunk <= 0) { Interlocked.Increment(ref run.Skipped); return null; }

                // Same-size files often share the first 64 KB (headers, zero padding, game archives).
                // Sampling the middle and the tail too means those only get a full read when they
                // really might be identical; the full hash still decides what goes in a group.
                var offsets = new long[]
                {
                    0,
                    Math.Max(0, entry.Size / 2 - chunk / 2),
                    Math.Max(0, entry.Size - chunk),
                };
                var buffer = new byte[chunk];

                using (var file = new FileStream(entry.Path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan))
                using (var sha = SHA256.Create())
                {
                    for (int i = 0; i < offsets.Length; i++)
                    {
                        if (!WaitForScan(run)) return null;
                        file.Seek(offsets[i], SeekOrigin.Begin);

                        int got = 0;
                        while (got < chunk)
                        {
                            if (run.Cancel) return null;
                            int read = file.Read(buffer, got, chunk - got);
                            if (read <= 0) break;
                            got += read;
                            Interlocked.Add(ref run.BytesRead, read);
                        }

                        if (got < chunk)
                        {
                            // Shorter than the scan recorded, so it is not the file that was indexed.
                            Interlocked.Increment(ref run.Skipped);
                            return null;
                        }
                        sha.TransformBlock(buffer, 0, chunk, buffer, 0);
                    }

                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    Interlocked.Increment(ref run.Checked);
                    return HexOf(sha.Hash);
                }
            }
            catch
            {
                Interlocked.Increment(ref run.Skipped);
                return null;
            }
        }

        private static string FullHash(DupEntry entry, DupesRun run)
        {
            try
            {
                if (!WaitForScan(run)) return null;

                var info = new FileInfo(entry.Path);
                if (!info.Exists) { Interlocked.Increment(ref run.Skipped); return null; }
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0) { Interlocked.Increment(ref run.Skipped); return null; }

                using (var file = new FileStream(entry.Path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, DupeBufferBytes, FileOptions.SequentialScan))
                using (var sha = SHA256.Create())
                {
                    var buffer = new byte[DupeBufferBytes];
                    long total = 0;
                    while (true)
                    {
                        if (!WaitForScan(run)) return null;
                        int read = file.Read(buffer, 0, buffer.Length);
                        if (read <= 0) break;
                        sha.TransformBlock(buffer, 0, read, buffer, 0);
                        total += read;
                        Interlocked.Add(ref run.BytesRead, read);
                    }
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    if (total != entry.Size) { Interlocked.Increment(ref run.Skipped); return null; }
                    return HexOf(sha.Hash);
                }
            }
            catch
            {
                Interlocked.Increment(ref run.Skipped);
                return null;
            }
        }

        private static string HexOf(byte[] bytes)
        {
            var text = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++) text.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
            return text.ToString();
        }

        private static DupCopy BuildCopy(DupEntry entry)
        {
            long mtime = 0;
            int risk = RiskNone;
            string why = string.Empty;

            try
            {
                var info = new FileInfo(entry.Path);
                if (info.Exists)
                {
                    mtime = (long)(info.LastWriteTimeUtc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
                }
            }
            catch
            {
            }

            FileRisk(entry.Path, Path.GetFileName(entry.Path), out risk, out why);
            return new DupCopy { Path = entry.Path, Mtime = mtime, Risk = risk, Why = why };
        }

        /// <summary>Uses the scan already in memory: no second walk of the drive.</summary>
        private static void CollectIndexed(ScanSession session, List<DupEntry> entries, long min, DupesRun run)
        {
            FileHit[] index = session.Index;
            if (index == null) return;

            int count = 0;
            for (int i = 0; i < index.Length; i++)
            {
                if (index[i].Size < min || index[i].Size <= 0) continue;
                count++;
            }
            if (count == 0) return;

            var sizes = new long[count];
            var ids = new int[count];
            int at = 0;
            for (int i = 0; i < index.Length; i++)
            {
                if (index[i].Size < min || index[i].Size <= 0) continue;
                sizes[at] = index[i].Size;
                ids[at] = i;
                at++;
            }
            Array.Sort(sizes, ids);

            // Paths are only worth building for files whose size another file shares.
            for (int start = 0; start < count; )
            {
                int end = start + 1;
                while (end < count && sizes[end] == sizes[start]) end++;
                if (end - start >= 2)
                {
                    for (int i = start; i < end; i++)
                    {
                        if (run.Cancel) return;
                        FileHit hit = index[ids[i]];
                        string folder = session.PathOf(hit.Parent);
                        entries.Add(new DupEntry { Path = JoinPath(folder, hit.Name), Size = hit.Size });
                    }
                }
                start = end;
            }
        }

        /// <summary>Fallback for a drive that has not been scanned yet.</summary>
        private static void CollectWalk(string root, List<DupEntry> entries, long min, DupesRun run)
        {
            var pending = new Stack<string>();
            pending.Push(root);

            while (pending.Count > 0)
            {
                if (run.Cancel) return;
                string dir = pending.Pop();
                string pattern = dir.EndsWith("\\", StringComparison.Ordinal) ? dir + "*" : dir + "\\*";
                Win32FindData data;
                IntPtr handle = OpenFind(pattern, out data);
                if (handle == InvalidHandle || handle == IntPtr.Zero) continue;

                try
                {
                    do
                    {
                        if (run.Cancel) return;
                        string name = data.FileName;
                        if (name == "." || name == "..") continue;
                        uint attributes = data.FileAttributes;
                        if ((attributes & FileAttributeReparsePoint) != 0) continue;
                        if ((attributes & FileAttributeDirectory) != 0)
                        {
                            pending.Push(Path.Combine(dir, name));
                            continue;
                        }

                        long size = ((long)data.SizeHigh << 32) | data.SizeLow;
                        if (size < min || size <= 0) continue;
                        entries.Add(new DupEntry { Path = Path.Combine(dir, name), Size = size });
                    }
                    while (FindNextFileW(handle, out data));
                }
                finally
                {
                    FindClose(handle);
                }
            }

            entries.Sort(delegate (DupEntry a, DupEntry b) { return a.Size.CompareTo(b.Size); });
            int write = 0;
            for (int read = 0; read < entries.Count; )
            {
                int last = read + 1;
                while (last < entries.Count && entries[last].Size == entries[read].Size) last++;
                if (last - read >= 2)
                {
                    for (int i = read; i < last; i++) entries[write++] = entries[i];
                }
                read = last;
            }
            if (write < entries.Count) entries.RemoveRange(write, entries.Count - write);
        }

        private static string DupesProgressJson()
        {
            DupesRun run = _dupes;
            if (run == null) return "{\"state\":\"idle\"}";

            long groups;
            long files;
            long reclaimable;
            DupesTotals(run, out groups, out files, out reclaimable);

            long elapsed = run.State == "running"
                ? (long)(DateTime.UtcNow - run.StartedAt).TotalMilliseconds
                : run.ElapsedMs;

            var json = new StringBuilder(320);
            json.Append("{\"state\":\"").Append(run.State).Append('"')
                .Append(",\"drive\":\"").Append(Esc(run.Drive)).Append('"')
                .Append(",\"min\":").Append(run.Min)
                .Append(",\"checked\":").Append(Interlocked.Read(ref run.Checked))
                .Append(",\"candidates\":").Append(run.Candidates)
                .Append(",\"bytesRead\":").Append(Interlocked.Read(ref run.BytesRead))
                .Append(",\"skipped\":").Append(Interlocked.Read(ref run.Skipped))
                .Append(",\"paused\":").Append(_scanActive ? "true" : "false")
                .Append(",\"elapsedMs\":").Append(elapsed)
                .Append(",\"groups\":").Append(groups)
                .Append(",\"files\":").Append(files)
                .Append(",\"reclaimable\":").Append(reclaimable)
                .Append(",\"error\":\"").Append(Esc(run.Error)).Append("\"}");
            return json.ToString();
        }

        private static string DupesResultJson()
        {
            DupesRun run = _dupes;
            if (run == null) return "{\"state\":\"idle\"}";

            List<DupGroup> groups;
            lock (DupesGate) groups = new List<DupGroup>(run.Groups);

            long files = 0;
            long reclaimable = 0;
            var json = new StringBuilder(65536);
            json.Append("{\"state\":\"").Append(run.State).Append('"')
                .Append(",\"drive\":\"").Append(Esc(run.Drive)).Append('"')
                .Append(",\"min\":").Append(run.Min)
                .Append(",\"checked\":").Append(Interlocked.Read(ref run.Checked))
                .Append(",\"candidates\":").Append(run.Candidates)
                .Append(",\"bytesRead\":").Append(Interlocked.Read(ref run.BytesRead))
                .Append(",\"skipped\":").Append(Interlocked.Read(ref run.Skipped))
                .Append(",\"elapsedMs\":").Append(run.ElapsedMs)
                .Append(",\"groups\":[");

            for (int i = 0; i < groups.Count; i++)
            {
                DupGroup group = groups[i];
                files += group.Copies.Count;
                reclaimable += group.Reclaimable;

                if (i > 0) json.Append(',');
                json.Append("{\"id\":\"").Append(group.Id).Append('"')
                    .Append(",\"size\":").Append(group.Size)
                    .Append(",\"reclaimable\":").Append(group.Reclaimable)
                    .Append(",\"copies\":[");

                for (int c = 0; c < group.Copies.Count; c++)
                {
                    DupCopy copy = group.Copies[c];
                    if (c > 0) json.Append(',');
                    json.Append("{\"path\":\"").Append(Esc(copy.Path)).Append('"')
                        .Append(",\"mtime\":").Append(copy.Mtime)
                        .Append(",\"risk\":\"").Append(RiskName(copy.Risk)).Append('"')
                        .Append(",\"why\":\"").Append(Esc(copy.Why)).Append("\"}");
                }

                json.Append("]}");
            }

            json.Append("],\"files\":").Append(files)
                .Append(",\"reclaimable\":").Append(reclaimable).Append('}');
            return json.ToString();
        }

        private static void HandleDupesDelete(NetworkStream stream, string path)
        {
            string single = QueryValue(path, "path");
            string groupId = QueryValue(path, "group");
            string keep = QueryValue(path, "keep");
            bool recycle = QueryValue(path, "recycle") == "1";

            DupesRun run = _dupes;
            // A cancelled re-run keeps the previous results, and those are still safe to clean up.
            if (run == null || (run.State != "done" && run.State != "cancelled"))
            {
                WriteJson(stream, "409 Conflict", "{\"error\":\"Run the duplicate check first\"}");
                return;
            }

            var targets = new List<string>();
            DupGroup group = null;

            lock (DupesGate)
            {
                if (!string.IsNullOrEmpty(groupId))
                {
                    for (int i = 0; i < run.Groups.Count && group == null; i++)
                    {
                        if (string.Equals(run.Groups[i].Id, groupId, StringComparison.OrdinalIgnoreCase)) group = run.Groups[i];
                    }
                }
                else if (!string.IsNullOrEmpty(single))
                {
                    for (int i = 0; i < run.Groups.Count && group == null; i++)
                    {
                        for (int c = 0; c < run.Groups[i].Copies.Count; c++)
                        {
                            if (!string.Equals(run.Groups[i].Copies[c].Path, single, StringComparison.OrdinalIgnoreCase)) continue;
                            group = run.Groups[i];
                            break;
                        }
                    }
                }

                if (group == null)
                {
                    WriteJson(stream, "404 Not Found", "{\"error\":\"That group is gone - run the check again\"}");
                    return;
                }

                if (!string.IsNullOrEmpty(single))
                {
                    bool known = false;
                    for (int c = 0; c < group.Copies.Count; c++)
                    {
                        if (string.Equals(group.Copies[c].Path, single, StringComparison.OrdinalIgnoreCase)) known = true;
                    }
                    if (!known)
                    {
                        WriteJson(stream, "404 Not Found", "{\"error\":\"That copy is not in this group\"}");
                        return;
                    }
                    targets.Add(single);
                }
                else
                {
                    for (int c = 0; c < group.Copies.Count; c++)
                    {
                        DupCopy copy = group.Copies[c];
                        if (!string.IsNullOrEmpty(keep) && string.Equals(copy.Path, keep, StringComparison.OrdinalIgnoreCase)) continue;
                        targets.Add(copy.Path);
                    }
                }

                if (targets.Count == 0)
                {
                    WriteJson(stream, "400 Bad Request", "{\"error\":\"Nothing to delete - that is the only copy\"}");
                    return;
                }
            }

            var deleted = new List<string>();
            var problems = new List<string[]>();
            long freed = 0;

            for (int i = 0; i < targets.Count; i++)
            {
                string target = targets[i];
                try
                {
                    var info = new FileInfo(target);
                    if (!info.Exists) throw new IOException("It is already gone");
                    long size = info.Length;

                    if (recycle)
                    {
                        string problem = ShellDelete(target);
                        if (problem != null) throw new IOException(problem);
                    }
                    else
                    {
                        File.SetAttributes(target, FileAttributes.Normal);
                        File.Delete(target);
                    }

                    freed += size;
                    deleted.Add(target);
                }
                catch (Exception error)
                {
                    problems.Add(new[] { target, error.Message });
                }
            }

            long groups;
            long files;
            long reclaimable;
            lock (DupesGate)
            {
                for (int i = 0; i < run.Groups.Count; i++)
                {
                    List<DupCopy> copies = run.Groups[i].Copies;
                    for (int c = copies.Count - 1; c >= 0; c--)
                    {
                        bool gone = false;
                        for (int d = 0; d < deleted.Count; d++)
                        {
                            if (string.Equals(copies[c].Path, deleted[d], StringComparison.OrdinalIgnoreCase)) gone = true;
                        }
                        if (gone) copies.RemoveAt(c);
                    }
                }
                run.Groups.RemoveAll(delegate (DupGroup candidate) { return candidate.Copies.Count < 2; });
                DupesTotalsLocked(run, out groups, out files, out reclaimable);
            }

            Log("Duplicate cleanup: " + deleted.Count + " deleted, " + problems.Count + " skipped, " + freed + " bytes");

            var json = new StringBuilder(512);
            json.Append("{\"deleted\":[");
            for (int i = 0; i < deleted.Count; i++)
            {
                if (i > 0) json.Append(',');
                json.Append('"').Append(Esc(deleted[i])).Append('"');
            }
            json.Append("],\"skipped\":[");
            for (int i = 0; i < problems.Count; i++)
            {
                if (i > 0) json.Append(',');
                json.Append("{\"path\":\"").Append(Esc(problems[i][0]))
                    .Append("\",\"error\":\"").Append(Esc(problems[i][1])).Append("\"}");
            }
            json.Append("],\"freed\":").Append(freed)
                .Append(",\"groups\":").Append(groups)
                .Append(",\"files\":").Append(files)
                .Append(",\"reclaimable\":").Append(reclaimable).Append('}');
            WriteJson(stream, "200 OK", json.ToString());
        }

        private static void DupesTotalsLocked(DupesRun run, out long groups, out long files, out long reclaimable)
        {
            groups = run.Groups.Count;
            files = 0;
            reclaimable = 0;
            for (int i = 0; i < run.Groups.Count; i++)
            {
                files += run.Groups[i].Copies.Count;
                reclaimable += run.Groups[i].Reclaimable;
            }
        }

        private static void DupesTotals(DupesRun run, out long groups, out long files, out long reclaimable)
        {
            lock (DupesGate) DupesTotalsLocked(run, out groups, out files, out reclaimable);
        }

        /* --------------------------------------------------------------- recycle -- */

        /// <summary>Moves a file or folder to the Recycle Bin. Returns null on success, else the reason.</summary>
        private static string ShellDelete(string fullPath)
        {
            string problem = null;
            var worker = new Thread(() =>
            {
                try
                {
                    var operation = new ShellFileOp
                    {
                        wFunc = FoDelete,
                        pFrom = fullPath + "\0\0",
                        fFlags = (ushort)(FofAllowUndo | FofNoConfirmation | FofSilent | FofNoErrorUi | FofNoConfirmMkDir),
                    };

                    int code = SHFileOperation(ref operation);
                    if (code != 0) throw new IOException("The Recycle Bin refused it (code " + code + ").");
                    if (operation.fAnyOperationsAborted) throw new IOException("Windows cancelled the delete.");
                    if (File.Exists(fullPath) || Directory.Exists(fullPath)) throw new IOException("Windows could not move it to the Recycle Bin.");
                }
                catch (Exception error)
                {
                    problem = error.Message;
                }
            });

            worker.SetApartmentState(ApartmentState.STA);
            worker.IsBackground = true;
            worker.Start();
            worker.Join();
            return problem;
        }

        private static string PathOf(List<DirEntry> nodes, int id)
        {
            var parts = new List<string>();
            int current = id;
            while (current >= 0 && current < nodes.Count)
            {
                parts.Add(nodes[current].Name);
                current = nodes[current].Parent;
            }
            parts.Reverse();

            var path = new StringBuilder(260);
            for (int i = 0; i < parts.Count; i++)
            {
                if (i > 0 && path.Length > 0 && path[path.Length - 1] != '\\') path.Append('\\');
                path.Append(parts[i]);
            }
            return path.ToString();
        }

        private static bool TryWriteLine(NetworkStream stream, string line)
        {
            byte[] payload = Encoding.UTF8.GetBytes(line + "\n");
            try
            {
                stream.Write(payload, 0, payload.Length);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string QueryValue(string path, string key)
        {
            int query = path.IndexOf('?');
            if (query < 0) return string.Empty;
            string[] pairs = path.Substring(query + 1).Split('&');
            foreach (string pair in pairs)
            {
                int equals = pair.IndexOf('=');
                string name = equals < 0 ? pair : pair.Substring(0, equals);
                if (!string.Equals(name, key, StringComparison.OrdinalIgnoreCase)) continue;
                string value = equals < 0 ? string.Empty : pair.Substring(equals + 1);
                return Uri.UnescapeDataString(value.Replace("+", " "));
            }
            return string.Empty;
        }

        /* ------------------------------------------------------------- updates -- */

        private sealed class PendingUpdate
        {
            public string Version;
            public string Notes;
            public string Sha256;
            public string Url;
        }

        private static readonly object UpdateGate = new object();
        private static PendingUpdate _pending;
        private static string _updateError = string.Empty;
        private static long _updateCheckedAt;

        private static void UpdateLoop()
        {
            Thread.Sleep(5000);
            while (true)
            {
                try
                {
                    CheckForUpdate();
                }
                catch
                {
                }
                Thread.Sleep((int)TimeSpan.FromHours(6).TotalMilliseconds);
            }
        }

        private static void CheckForUpdate()
        {
            lock (UpdateGate)
            {
                _updateCheckedAt = UnixNow();
                try
                {
                    string url = ManifestUrl + (ManifestUrl.IndexOf('?') >= 0 ? "&" : "?") + "t=" + _updateCheckedAt;
                    string json;
                    using (var client = new WebClient())
                    {
                        client.Headers["User-Agent"] = "DiskSort/" + Version;
                        json = client.DownloadString(url);
                    }

                    string version = JsonString(json, "version");
                    string sha = JsonString(json, "sha256");
                    string file = JsonString(json, "url");
                    string notes = JsonString(json, "notes");

                    if (string.IsNullOrEmpty(version) || string.IsNullOrEmpty(sha) || string.IsNullOrEmpty(file))
                    {
                        throw new InvalidOperationException("The update manifest is incomplete");
                    }

                    if (IsNewer(version, Version))
                    {
                        _pending = new PendingUpdate { Version = version, Notes = notes ?? string.Empty, Sha256 = sha, Url = file };
                    }
                    else
                    {
                        _pending = null;
                    }
                    _updateError = string.Empty;
                }
                catch (Exception error)
                {
                    _updateError = error.Message;
                }
            }
        }

        private static bool IsNewer(string candidate, string current)
        {
            int[] left = VersionParts(candidate);
            int[] right = VersionParts(current);
            int length = Math.Max(left.Length, right.Length);
            for (int i = 0; i < length; i++)
            {
                int a = i < left.Length ? left[i] : 0;
                int b = i < right.Length ? right[i] : 0;
                if (a != b) return a > b;
            }
            return false;
        }

        private static int[] VersionParts(string value)
        {
            string text = (value ?? string.Empty).TrimStart('v', 'V');
            string[] pieces = text.Split('.', '-', '+');
            var parts = new int[pieces.Length];
            for (int i = 0; i < pieces.Length; i++)
            {
                int number;
                int.TryParse(pieces[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out number);
                parts[i] = number;
            }
            return parts;
        }

        private static string VersionJson()
        {
            var json = new StringBuilder();
            json.Append("{\"app\":\"").Append(AppId)
                .Append("\",\"version\":\"").Append(Esc(Version))
                .Append("\",\"packaged\":true,\"repo\":\"").Append(Repo)
                .Append("\",\"releases\":\"").Append(ReleasesUrl)
                .Append("\",\"update\":{\"available\":").Append(_pending != null ? "true" : "false")
                .Append(",\"latest\":").Append(_pending == null ? "null" : "\"" + Esc(_pending.Version) + "\"")
                .Append(",\"admin\":").Append(IsElevated() ? "true" : "false")
                .Append(",\"mode\":\"").Append(_lastTree == null ? "" : Esc(_lastTree.Mode))
                .Append("\",\"checkedAt\":").Append(_updateCheckedAt)
                .Append(",\"error\":\"").Append(Esc(_updateError)).Append("\"}}");
            return json.ToString();
        }

        private static string CheckUpdateJson()
        {
            CheckForUpdate();
            var json = new StringBuilder();
            json.Append("{\"available\":").Append(_pending != null ? "true" : "false")
                .Append(",\"current\":\"").Append(Esc(Version))
                .Append("\",\"latest\":").Append(_pending == null ? "null" : "\"" + Esc(_pending.Version) + "\"")
                .Append(",\"notes\":").Append(_pending == null ? "null" : "\"" + Esc(_pending.Notes) + "\"")
                .Append(",\"error\":\"").Append(Esc(_updateError))
                .Append("\",\"packaged\":true}");
            return json.ToString();
        }

        private static void HandleInstall(NetworkStream stream)
        {
            try
            {
                PendingUpdate update = _pending;
                if (update == null)
                {
                    CheckForUpdate();
                    update = _pending;
                }
                if (update == null) throw new InvalidOperationException("DiskSort is already up to date.");

                string staged = Path.Combine(Path.GetTempPath(), "DiskSort-" + update.Version + ".exe");
                using (var client = new WebClient())
                {
                    client.Headers["User-Agent"] = "DiskSort/" + Version;
                    client.DownloadFile(update.Url, staged);
                }

                string hash;
                using (var sha = SHA256.Create())
                using (FileStream file = File.OpenRead(staged))
                {
                    hash = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", string.Empty).ToLowerInvariant();
                }
                if (!string.Equals(hash, update.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(staged); } catch { }
                    throw new InvalidOperationException("The download failed its checksum check");
                }

                string target = Assembly.GetExecutingAssembly().Location;
                string script = Path.Combine(Path.GetTempPath(), "disksort-update-" + UnixNow() + ".bat");
                int ownPid = Process.GetCurrentProcess().Id;
                File.WriteAllText(script, UpdateScript(staged, target, ownPid), Encoding.Default);

                Log("installing " + update.Version + ": " + staged + " -> " + target + " via " + script);
                if (!StartDetached("cmd.exe /c \"" + script + "\""))
                {
                    throw new InvalidOperationException("Could not start the update helper");
                }
                Log("update batch started");

                WriteJson(stream, "200 OK", "{\"version\":\"" + Esc(update.Version) + "\",\"restarting\":true}");
                Thread.Sleep(200);
                // Release the port before the replacement copy starts.
                try { if (_listener != null) _listener.Close(); } catch { }
                Thread.Sleep(200);
                Environment.Exit(0);
            }
            catch (Exception error)
            {
                WriteJson(stream, "400 Bad Request", "{\"error\":\"" + Esc(error.Message) + "\"}");
            }
        }

        private static string UpdateScript(string staged, string target, int ownPid)
        {
            var script = new StringBuilder();
            script.Append("@echo off\r\n");
            script.Append("setlocal\r\n");
            script.Append("set /a tries=0\r\n");
            script.Append("set /a waited=0\r\n");
            // Wait for this process to release the exe and its port before swapping.
            script.Append(":waitold\r\n");
            script.Append("tasklist /fi \"PID eq ").Append(ownPid).Append("\" | find \"").Append(ownPid).Append("\" >nul 2>&1\r\n");
            script.Append("if errorlevel 1 goto swap\r\n");
            script.Append("set /a waited+=1\r\n");
            script.Append("if %waited% geq 60 goto swap\r\n");
            script.Append("ping 127.0.0.1 -n 2 >nul\r\n");
            script.Append("goto waitold\r\n");
            script.Append(":swap\r\n");
            script.Append("ping 127.0.0.1 -n 2 >nul\r\n");
            script.Append(":retry\r\n");
            script.Append("move /y \"").Append(staged).Append("\" \"").Append(target).Append("\" >nul 2>&1\r\n");
            script.Append("if not errorlevel 1 goto launch\r\n");
            script.Append("set /a tries+=1\r\n");
            script.Append("if %tries% geq 40 goto giveup\r\n");
            script.Append("ping 127.0.0.1 -n 2 >nul\r\n");
            script.Append("goto retry\r\n");
            script.Append(":launch\r\n");
            script.Append("set DISKSORT_SILENT=1\r\n");
            script.Append("start \"\" \"").Append(target).Append("\"\r\n");
            script.Append("del \"%~f0\"\r\n");
            script.Append("exit /b 0\r\n");
            script.Append(":giveup\r\n");
            script.Append("del \"%~f0\"\r\n");
            script.Append("exit /b 1\r\n");
            return script.ToString();
        }

        /* ----------------------------------------------------------------- json -- */

        private static string Esc(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            var escaped = new StringBuilder(value.Length + 8);
            foreach (char c in value)
            {
                switch (c)
                {
                    case '"': escaped.Append("\\\""); break;
                    case '\\': escaped.Append("\\\\"); break;
                    case '\n': escaped.Append("\\n"); break;
                    case '\r': escaped.Append("\\r"); break;
                    case '\t': escaped.Append("\\t"); break;
                    default:
                        if (c < ' ') escaped.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else escaped.Append(c);
                        break;
                }
            }
            return escaped.ToString();
        }

        private static string JsonString(string json, string key)
        {
            if (json == null) return null;
            int at = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (at < 0) return null;
            int colon = json.IndexOf(':', at + key.Length + 2);
            if (colon < 0) return null;
            int open = json.IndexOf('"', colon + 1);
            if (open < 0) return null;

            var value = new StringBuilder();
            for (int i = open + 1; i < json.Length; i++)
            {
                char c = json[i];
                if (c == '"') return value.ToString();
                if (c != '\\')
                {
                    value.Append(c);
                    continue;
                }
                i++;
                if (i >= json.Length) break;
                char next = json[i];
                switch (next)
                {
                    case 'n': value.Append('\n'); break;
                    case 'r': value.Append('\r'); break;
                    case 't': value.Append('\t'); break;
                    case 'u':
                        if (i + 4 < json.Length)
                        {
                            int code;
                            if (int.TryParse(json.Substring(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                            {
                                value.Append((char)code);
                                i += 4;
                            }
                        }
                        break;
                    default: value.Append(next); break;
                }
            }
            return value.ToString();
        }
    }
}
