using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PCStatsWidget.Services;

public sealed class FpsSnapshot
{
    public int Fps { get; init; }
    public bool HasActive3D { get; init; }
    public string SourceName { get; init; } = "Masaüstü";
}

public sealed class FpsMonitorService : IDisposable
{
    // ETW Provider GUIDs (PresentMon / RTSS standard)
    private static readonly Guid DxgiProviderGuid = new Guid("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private static readonly Guid D3D9ProviderGuid = new Guid("783ACA0A-790E-4D7F-8451-AA850511C6B9");
    private static readonly Guid DxgKrnlProviderGuid = new Guid("802EC45A-1E99-4B83-9920-87C98277BA9D");

    // Event IDs
    private const ushort DXGI_PRESENT_START = 42;
    private const ushort DXGI_PRESENT_MPO_START = 55;
    private const ushort D3D9_PRESENT_START = 1;
    private const ushort DXGKRNL_PRESENT_INFO = 184;

    // Flags
    private const uint DXGI_PRESENT_TEST = 0x00000001;
    private const ushort EVENT_HEADER_FLAG_32_BIT_HEADER = 0x0020;

    private const string SESSION_NAME = "PCStatsWidget_PresentMon_ETW";

    // Kabuk/sistem süreçleri (oyun/uygulama FPS'i olarak gösterilmez)
    private static readonly HashSet<string> IgnoredShellProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "dwm", "SearchHost", "ShellExperienceHost", "StartMenuExperienceHost",
        "TextInputHost", "ApplicationFrameHost", "SystemSettings", "LockApp", "Taskmgr",
        "Widgets", "WidgetService", "SearchApp", "sihost", "csrss", "winlogon",
        "conhost", "OpenConsole", "PCStatsWidget"
    };

    // Tarayıcı ve editör süreçleri (sadece ön planda gerçekten akıcı video/WebGL >= 15 FPS çiziyorsa gösterilir, imleç yanıp sönmesinde gösterilmez)
    private static readonly HashSet<string> DesktopAppProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera",
        "code", "antigravity", "devenv", "rider64",
        "discord", "spotify", "steamwebhelper", "epicgameslauncher",
        "WindowsTerminal", "powershell", "pwsh", "cmd"
    };

    private sealed class ProcessFrameTracker
    {
        private readonly long[] _timestamps = new long[1024];
        private int _head;
        private int _count;
        private readonly object _sync = new object();

        public long LastRuntimePresentTicks;
        public long LastAcceptedFrameTicks;
        public double SmoothedFps;
        public string ProcessName = "";
        public bool IsIgnoredShell;
        public bool IsDesktopApp;
        public bool MetadataResolved;

        public void RecordFrame(long timestamp, long minIntervalTicks)
        {
            lock (_sync)
            {
                // Aynı kare içinde birden fazla alt Present olayını (ör. DXGI Present + MPO Present) tek kare say
                if (timestamp - LastAcceptedFrameTicks < minIntervalTicks)
                    return;

                LastAcceptedFrameTicks = timestamp;
                _timestamps[_head] = timestamp;
                _head = (_head + 1) & 1023; // % 1024
                if (_count < 1024)
                    _count++;
            }
        }

        public double CalculateFps(long nowTicks, long windowTicks, long maxStaleTicks)
        {
            lock (_sync)
            {
                if (_count < 2)
                    return 0.0;

                int newestIdx = (_head - 1 + 1024) & 1023;
                long newestTs = _timestamps[newestIdx];

                // Son kareden bu yana çok süre geçtiyse süreç artık aktif kare çizmiyordur
                if (nowTicks - newestTs > maxStaleTicks)
                {
                    SmoothedFps = 0.0;
                    return 0.0;
                }

                long cutoff = nowTicks - windowTicks;
                long oldestInWindow = newestTs;
                int framesInWindow = 0;

                for (int i = 0; i < _count; i++)
                {
                    int idx = (_head - 1 - i + 1024) & 1023;
                    long ts = _timestamps[idx];
                    if (ts < cutoff)
                        break;

                    oldestInWindow = ts;
                    framesInWindow++;
                }

                if (framesInWindow < 2 || newestTs <= oldestInWindow)
                    return 0.0;

                double spanSeconds = (double)(newestTs - oldestInWindow) / Stopwatch.Frequency;
                if (spanSeconds <= 0.001)
                    return 0.0;

                // Gerçek Frame-to-Frame FPS = (N - 1) / (t_last - t_first)
                double rawFps = (framesInWindow - 1) / spanSeconds;
                if (rawFps <= 0.0 || rawFps > 2000.0)
                    return 0.0;

                if (SmoothedFps <= 1.0 || Math.Abs(rawFps - SmoothedFps) > 15.0)
                {
                    SmoothedFps = rawFps;
                }
                else
                {
                    SmoothedFps = (SmoothedFps * 0.35) + (rawFps * 0.65);
                }

                return SmoothedFps;
            }
        }
    }

    private readonly ConcurrentDictionary<uint, ProcessFrameTracker> _trackers = new ConcurrentDictionary<uint, ProcessFrameTracker>();
    private readonly uint _currentAppPid = (uint)Environment.ProcessId;
    private readonly long _minFrameIntervalTicks = Math.Max(1L, Stopwatch.Frequency / 5000); // 0.2 ms (max 5000 FPS)

    private ulong _sessionHandle;
    private ulong _traceHandle = INVALID_PROCESSTRACE_HANDLE;
    private Thread? _etwThread;
    private volatile bool _running;
    private EventRecordCallback? _callbackDelegate;
    private uint _lastActiveGamePid;

    public bool IsEtwActive { get; private set; }

    public FpsMonitorService()
    {
        StartEtwSession();
    }

    public FpsSnapshot ReadSnapshot()
    {
        long now = Stopwatch.GetTimestamp();
        long windowTicks = Stopwatch.Frequency;             // 1.0 saniye pencere
        long maxStaleTicks = (long)(Stopwatch.Frequency * 0.65); // 650 ms hareketsizlik eşiği

        uint fgPid = Win32Helper.GetForegroundProcessId();

        // Kullanıcı widget'a tıkladıysa en son aktif oyunun PID'sini koru
        if (fgPid == _currentAppPid && _lastActiveGamePid != 0)
        {
            fgPid = _lastActiveGamePid;
        }

        // 1. Öncelik: Ön plandaki pencere (Oyun veya aktif 3D uygulama)
        if (fgPid != 0 && fgPid != _currentAppPid && _trackers.TryGetValue(fgPid, out var fgTracker))
        {
            EnsureMetadata(fgPid, fgTracker);
            if (!fgTracker.IsIgnoredShell)
            {
                double fps = fgTracker.CalculateFps(now, windowTicks, maxStaleTicks);
                int rounded = (int)Math.Round(fps);

                // Oyunlar için >= 3 FPS, masaüstü/tarayıcı uygulamaları için >= 20 FPS (video/WebGL) göster
                int minThreshold = fgTracker.IsDesktopApp ? 20 : 3;
                if (rounded >= minThreshold)
                {
                    if (!fgTracker.IsDesktopApp)
                        _lastActiveGamePid = fgPid;

                    return new FpsSnapshot
                    {
                        Fps = rounded,
                        HasActive3D = true,
                        SourceName = TruncateName(fgTracker.ProcessName)
                    };
                }
            }
        }

        // 2. Öncelik: Arka planda veya çerçevesiz pencerede aktif çalışan gerçek bir 3D Oyun var mı?
        double bestGameFps = 0.0;
        ProcessFrameTracker? bestGameTracker = null;
        uint bestPid = 0;

        foreach (var kvp in _trackers)
        {
            uint pid = kvp.Key;
            if (pid == _currentAppPid) continue;

            var tracker = kvp.Value;
            EnsureMetadata(pid, tracker);

            if (tracker.IsIgnoredShell || tracker.IsDesktopApp)
                continue;

            double fps = tracker.CalculateFps(now, windowTicks, maxStaleTicks);
            if (fps > bestGameFps)
            {
                bestGameFps = fps;
                bestGameTracker = tracker;
                bestPid = pid;
            }
        }

        int bestRounded = (int)Math.Round(bestGameFps);
        if (bestRounded >= 5 && bestGameTracker != null)
        {
            _lastActiveGamePid = bestPid;
            return new FpsSnapshot
            {
                Fps = bestRounded,
                HasActive3D = true,
                SourceName = TruncateName(bestGameTracker.ProcessName)
            };
        }

        // Aktif bir 3D oyun yoksa sahte sabit sayı üretme
        return new FpsSnapshot
        {
            Fps = 0,
            HasActive3D = false,
            SourceName = IsEtwActive ? "Masaüstü" : "İzin Gerekli"
        };
    }

    private static void EnsureMetadata(uint pid, ProcessFrameTracker tracker)
    {
        if (tracker.MetadataResolved) return;
        tracker.MetadataResolved = true;

        try
        {
            using var proc = Process.GetProcessById((int)pid);
            string name = proc.ProcessName;
            tracker.ProcessName = string.IsNullOrWhiteSpace(name) ? $"PID {pid}" : name;
            tracker.IsIgnoredShell = IgnoredShellProcesses.Contains(name);
            tracker.IsDesktopApp = DesktopAppProcesses.Contains(name);
        }
        catch
        {
            tracker.ProcessName = $"PID {pid}";
            tracker.IsIgnoredShell = true;
        }
    }

    private static string TruncateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "3D";
        return name.Length > 11 ? name.Substring(0, 11) : name;
    }

    private void StartEtwSession()
    {
        try
        {
            _running = true;
            _etwThread = new Thread(EtwWorkerLoop)
            {
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
                Name = "PresentMon_ETW_Thread"
            };
            _etwThread.Start();
        }
        catch
        {
            IsEtwActive = false;
        }
    }

    private void EtwWorkerLoop()
    {
        IntPtr propPtr = IntPtr.Zero;
        IntPtr loggerNamePtr = IntPtr.Zero;

        try
        {
            int sessionNameBytes = (SESSION_NAME.Length + 1) * 2;
            int totalSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>() + sessionNameBytes + 256;
            propPtr = Marshal.AllocHGlobal(totalSize);
            RtlZeroMemory(propPtr, (UIntPtr)totalSize);

            var props = new EVENT_TRACE_PROPERTIES
            {
                Wnode = new WNODE_HEADER
                {
                    BufferSize = (uint)totalSize,
                    Flags = WNODE_FLAG_TRACED_GUID,
                    ClientContext = 1 // QueryPerformanceCounter (QPC)
                },
                BufferSize = 64,
                MinimumBuffers = 16,
                MaximumBuffers = 64,
                FlushTimer = 1,
                LogFileMode = EVENT_TRACE_REAL_TIME_MODE | EVENT_TRACE_NO_PER_PROCESSOR_BUFFERING,
                LoggerNameOffset = (uint)Marshal.SizeOf<EVENT_TRACE_PROPERTIES>()
            };

            Marshal.StructureToPtr(props, propPtr, false);

            // Önceki açık kalmış oturum varsa durdur
            ControlTraceW(0, SESSION_NAME, propPtr, EVENT_TRACE_CONTROL_STOP);

            RtlZeroMemory(propPtr, (UIntPtr)totalSize);
            Marshal.StructureToPtr(props, propPtr, false);

            uint status = StartTraceW(out _sessionHandle, SESSION_NAME, propPtr);
            if (status != 0)
            {
                IsEtwActive = false;
                return;
            }

            // 1. DirectX 10/11/12 (DXGI)
            Guid dxgiGuid = DxgiProviderGuid;
            EnableTraceEx2(_sessionHandle, ref dxgiGuid, EVENT_CONTROL_CODE_ENABLE_PROVIDER, TRACE_LEVEL_INFORMATION, 0, 0, 0, IntPtr.Zero);

            // 2. DirectX 9 (D3D9)
            Guid d3d9Guid = D3D9ProviderGuid;
            EnableTraceEx2(_sessionHandle, ref d3d9Guid, EVENT_CONTROL_CODE_ENABLE_PROVIDER, TRACE_LEVEL_INFORMATION, 0, 0, 0, IntPtr.Zero);

            // 3. Vulkan / OpenGL / WDDM Kernel Present (DxgKrnl - Base Keyword = 0x1)
            Guid dxgKrnlGuid = DxgKrnlProviderGuid;
            EnableTraceEx2(_sessionHandle, ref dxgKrnlGuid, EVENT_CONTROL_CODE_ENABLE_PROVIDER, TRACE_LEVEL_INFORMATION, 0x1UL, 0, 0, IntPtr.Zero);

            _callbackDelegate = OnEventRecord;
            loggerNamePtr = Marshal.StringToHGlobalUni(SESSION_NAME);

            var logfile = new EVENT_TRACE_LOGFILEW_X64
            {
                LoggerName = loggerNamePtr,
                ProcessTraceMode = PROCESS_TRACE_MODE_REAL_TIME | PROCESS_TRACE_MODE_EVENT_RECORD | PROCESS_TRACE_MODE_RAW_TIMESTAMP,
                EventRecordCallback = Marshal.GetFunctionPointerForDelegate(_callbackDelegate)
            };

            _traceHandle = OpenTraceW(ref logfile);
            if (_traceHandle == INVALID_PROCESSTRACE_HANDLE || _traceHandle == 0)
            {
                IsEtwActive = false;
                return;
            }

            IsEtwActive = true;
            ulong[] handles = new ulong[] { _traceHandle };
            ProcessTrace(handles, 1, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
            IsEtwActive = false;
        }
        finally
        {
            if (loggerNamePtr != IntPtr.Zero)
                Marshal.FreeHGlobal(loggerNamePtr);

            if (propPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(propPtr);
        }
    }

    private void OnEventRecord(ref EVENT_RECORD record)
    {
        if (!_running) return;

        uint pid = record.EventHeader.ProcessId;
        if (pid == 0 || pid == _currentAppPid) return;

        ushort eventId = record.EventHeader.EventDescriptor.Id;
        Guid provider = record.EventHeader.ProviderId;

        if (provider == DxgiProviderGuid)
        {
            if (eventId != DXGI_PRESENT_START && eventId != DXGI_PRESENT_MPO_START)
                return;

            // DXGI_PRESENT_TEST (0x1) ekrana kare basmayan durum kontrolüdür; mutlaka filtrelenmelidir!
            if (eventId == DXGI_PRESENT_START && record.UserData != IntPtr.Zero)
            {
                int flagsOffset = (record.EventHeader.Flags & EVENT_HEADER_FLAG_32_BIT_HEADER) != 0 ? 4 : 8;
                if (record.UserDataLength >= flagsOffset + 4)
                {
                    uint presentFlags = (uint)Marshal.ReadInt32(record.UserData, flagsOffset);
                    if ((presentFlags & DXGI_PRESENT_TEST) != 0)
                        return;
                }
            }

            long now = Stopwatch.GetTimestamp();
            var tracker = _trackers.GetOrAdd(pid, _ => new ProcessFrameTracker());
            tracker.LastRuntimePresentTicks = now;
            tracker.RecordFrame(now, _minFrameIntervalTicks);
        }
        else if (provider == D3D9ProviderGuid)
        {
            if (eventId != D3D9_PRESENT_START)
                return;

            long now = Stopwatch.GetTimestamp();
            var tracker = _trackers.GetOrAdd(pid, _ => new ProcessFrameTracker());
            tracker.LastRuntimePresentTicks = now;
            tracker.RecordFrame(now, _minFrameIntervalTicks);
        }
        else if (provider == DxgKrnlProviderGuid)
        {
            if (eventId != DXGKRNL_PRESENT_INFO)
                return;

            long now = Stopwatch.GetTimestamp();
            var tracker = _trackers.GetOrAdd(pid, _ => new ProcessFrameTracker());

            // Eğer süreç zaten DXGI veya D3D9 Present gönderiyorsa çift saymamak için DxgKrnl olayını atla
            if (now - tracker.LastRuntimePresentTicks < Stopwatch.Frequency * 2)
                return;

            tracker.RecordFrame(now, _minFrameIntervalTicks);
        }
    }

    public void Dispose()
    {
        _running = false;

        try
        {
            if (_traceHandle != INVALID_PROCESSTRACE_HANDLE && _traceHandle != 0)
            {
                CloseTrace(_traceHandle);
                _traceHandle = INVALID_PROCESSTRACE_HANDLE;
            }

            if (_sessionHandle != 0)
            {
                int totalSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>() + 512;
                IntPtr propPtr = Marshal.AllocHGlobal(totalSize);
                RtlZeroMemory(propPtr, (UIntPtr)totalSize);
                var props = new EVENT_TRACE_PROPERTIES
                {
                    Wnode = new WNODE_HEADER { BufferSize = (uint)totalSize },
                    LoggerNameOffset = (uint)Marshal.SizeOf<EVENT_TRACE_PROPERTIES>()
                };
                Marshal.StructureToPtr(props, propPtr, false);
                ControlTraceW(_sessionHandle, SESSION_NAME, propPtr, EVENT_TRACE_CONTROL_STOP);
                Marshal.FreeHGlobal(propPtr);
                _sessionHandle = 0;
            }
        }
        catch
        {
            // Kapanış hatalarını yoksay
        }
    }

    #region Native Win32 ETW Interop (64-bit Exact Offsets)

    private const uint WNODE_FLAG_TRACED_GUID = 0x00020000;
    private const uint EVENT_TRACE_REAL_TIME_MODE = 0x00000100;
    private const uint EVENT_TRACE_NO_PER_PROCESSOR_BUFFERING = 0x10000000;
    private const uint EVENT_TRACE_CONTROL_STOP = 1;
    private const uint EVENT_CONTROL_CODE_ENABLE_PROVIDER = 1;
    private const byte TRACE_LEVEL_INFORMATION = 4;

    private const uint PROCESS_TRACE_MODE_REAL_TIME = 0x00000100;
    private const uint PROCESS_TRACE_MODE_RAW_TIMESTAMP = 0x00001000;
    private const uint PROCESS_TRACE_MODE_EVENT_RECORD = 0x10000000;
    private const ulong INVALID_PROCESSTRACE_HANDLE = ulong.MaxValue;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void EventRecordCallback(ref EVENT_RECORD EventRecord);

    [DllImport("kernel32.dll")]
    private static extern void RtlZeroMemory(IntPtr dst, UIntPtr length);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint StartTraceW(out ulong TraceHandle, string InstanceName, IntPtr Properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ControlTraceW(ulong TraceHandle, string InstanceName, IntPtr Properties, uint ControlCode);

    [DllImport("advapi32.dll")]
    private static extern uint EnableTraceEx2(
        ulong TraceHandle,
        ref Guid ProviderId,
        uint ControlCode,
        byte Level,
        ulong MatchAnyKeyword,
        ulong MatchAllKeyword,
        uint Timeout,
        IntPtr EnableParameters);

    [DllImport("advapi32.dll", EntryPoint = "OpenTraceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ulong OpenTraceW(ref EVENT_TRACE_LOGFILEW_X64 Logfile);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint ProcessTrace(ulong[] HandleArray, uint HandleCount, IntPtr StartTime, IntPtr EndTime);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint CloseTrace(ulong TraceHandle);

    [StructLayout(LayoutKind.Sequential)]
    private struct WNODE_HEADER
    {
        public uint BufferSize;
        public uint ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_PROPERTIES
    {
        public WNODE_HEADER Wnode;
        public uint BufferSize;
        public uint MinimumBuffers;
        public uint MaximumBuffers;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint FlushTimer;
        public uint EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers;
        public uint FreeBuffers;
        public uint EventsLost;
        public uint BuffersWritten;
        public uint LogBuffersLost;
        public uint RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset;
        public uint LoggerNameOffset;
    }

    /// <summary>
    /// Windows x64 SDK evntrace.h EVENT_TRACE_LOGFILEW birebir bellek düzeni (448 byte).
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 448)]
    private struct EVENT_TRACE_LOGFILEW_X64
    {
        [FieldOffset(0)]
        public IntPtr LogFileName;

        [FieldOffset(8)]
        public IntPtr LoggerName;

        [FieldOffset(16)]
        public long CurrentTime;

        [FieldOffset(24)]
        public uint BuffersRead;

        [FieldOffset(28)]
        public uint ProcessTraceMode;

        // [32..119]  EVENT_TRACE CurrentEvent (88 bytes on x64)
        // [120..399] TRACE_LOGFILE_HEADER LogfileHeader (280 bytes on x64)

        [FieldOffset(400)]
        public IntPtr BufferCallback;

        [FieldOffset(408)]
        public uint BufferSize;

        [FieldOffset(412)]
        public uint Filled;

        [FieldOffset(416)]
        public uint EventsLost;

        // [420..423] 4-byte alignment padding on x64

        [FieldOffset(424)]
        public IntPtr EventRecordCallback;

        [FieldOffset(432)]
        public uint IsKernelTrace;

        // [436..439] 4-byte alignment padding on x64

        [FieldOffset(440)]
        public IntPtr Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_DESCRIPTOR
    {
        public ushort Id;
        public byte Version;
        public byte Channel;
        public byte Level;
        public byte Opcode;
        public ushort Task;
        public ulong Keyword;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_HEADER
    {
        public ushort Size;
        public ushort HeaderType;
        public ushort Flags;
        public ushort EventProperty;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid ProviderId;
        public EVENT_DESCRIPTOR EventDescriptor;
        public ulong ProcessorTime;
        public Guid ActivityId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ETW_BUFFER_CONTEXT
    {
        public byte ProcessorNumber;
        public byte Alignment;
        public ushort LoggerId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_RECORD
    {
        public EVENT_HEADER EventHeader;
        public ETW_BUFFER_CONTEXT BufferContext;
        public ushort ExtendedDataCount;
        public ushort UserDataLength;
        public IntPtr ExtendedData;
        public IntPtr UserData;
        public IntPtr UserContext;
    }

    #endregion
}
