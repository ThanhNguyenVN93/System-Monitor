using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace frm_sys_monitor
{
    /// <summary>
    /// Foreground-process FPS from ETW Present events (DXGI / D3D9). Pure P/Invoke, no dependencies.
    /// Needs admin; if the session can't start, CurrentFps stays null and nothing throws.
    /// </summary>
    internal sealed class FpsReader : IDisposable
    {
        private const uint EVENT_TRACE_REAL_TIME_MODE = 0x00000100;
        private const uint EVENT_TRACE_NO_PER_PROCESSOR_BUFFERING = 0x10000000;
        private const uint WNODE_FLAG_TRACED_GUID = 0x00020000;
        private const uint PROCESS_TRACE_MODE_REAL_TIME = 0x00000100;
        private const uint PROCESS_TRACE_MODE_EVENT_RECORD = 0x10000000;
        private const uint EVENT_TRACE_CONTROL_STOP = 1;
        private const uint EVENT_CONTROL_CODE_ENABLE_PROVIDER = 1;
        private const byte TRACE_LEVEL_INFORMATION = 4;
        private const int ERROR_ALREADY_EXISTS = 183;

        private static readonly int PropsSize = IntPtr.Size == 8 ? 120 : 116; // sizeof(EVENT_TRACE_PROPERTIES)
        private const int PropsBufferBytes = 4096;
        private static readonly int LogFileNameOffsetField = PropsSize - 8;
        private static readonly int LoggerNameOffsetField = PropsSize - 4;

        private static readonly Guid DxgiGuid = new Guid("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
        private static readonly Guid D3D9Guid = new Guid("783ACA0A-790E-4D7F-8451-AA850511C6B9");
        private const ushort DxgiPresentStart = 42;
        private const ushort D3D9PresentStart = 1;

        private const long TicksPerSecond = 10000000L;   // FILETIME units (100 ns)
        private static readonly long FgCheckIntervalTicks = Stopwatch.Frequency / 4;

        private readonly int _ownPid = GetOwnPid();
        private readonly string _sessionName = "SystemMonitorFps_" + GetOwnPid();

        private static int GetOwnPid()
        {
            using (var p = Process.GetCurrentProcess()) return p.Id;
        }
        private readonly object _lock = new object();
        private readonly object _lifecycleLock = new object();
        private readonly Queue<long> _frames = new Queue<long>();

        private IntPtr _props = IntPtr.Zero;
        private ulong _sessionHandle;
        private ulong _traceHandle = ulong.MaxValue;
        private Thread _thread;
        private EventRecordCallbackDelegate _callback;   // keep alive for native code
        private int _disposed;

        private int _fgPid;
        private long _fgCheckedTick;
        private bool _fgChecked;
        private int _framePid;

        public FpsReader()
        {
            try { Start(); }
            catch { Cleanup(); }
        }

        public int? CurrentFps
        {
            get
            {
                if (Volatile.Read(ref _disposed) != 0) return null;
                long now = DateTime.UtcNow.ToFileTimeUtc();
                lock (_lock)
                {
                    while (_frames.Count > 0 && now - _frames.Peek() > TicksPerSecond * 3 / 2)
                        _frames.Dequeue();
                    if (_frames.Count < 2) return null;
                    int n = 0;
                    foreach (long t in _frames)
                        if (now - t <= TicksPerSecond) n++;
                    return n;
                }
            }
        }

        private void Start()
        {
            _props = Marshal.AllocHGlobal(PropsBufferBytes);
            int err = StartSession();
            if (err == ERROR_ALREADY_EXISTS)
            {
                // A stale session with our name (crashed previous run with same PID) — stop it and retry once.
                StopByName();
                err = StartSession();
            }
            if (err != 0) { Cleanup(); return; }

            Guid dxgi = DxgiGuid, d3d9 = D3D9Guid;
            bool ok = EnableTraceEx2(_sessionHandle, ref dxgi, EVENT_CONTROL_CODE_ENABLE_PROVIDER,
                          TRACE_LEVEL_INFORMATION, 0, 0, 0, IntPtr.Zero) == 0;
            ok |= EnableTraceEx2(_sessionHandle, ref d3d9, EVENT_CONTROL_CODE_ENABLE_PROVIDER,
                          TRACE_LEVEL_INFORMATION, 0, 0, 0, IntPtr.Zero) == 0;
            if (!ok) { Cleanup(); return; }

            _callback = OnEvent;
            var log = new EVENT_TRACE_LOGFILE
            {
                LoggerName = _sessionName,
                ProcessTraceMode = PROCESS_TRACE_MODE_REAL_TIME | PROCESS_TRACE_MODE_EVENT_RECORD,
                EventRecordCallback = Marshal.GetFunctionPointerForDelegate(_callback),
                CurrentEvent = new EVENT_TRACE { HeaderAndInstance = new byte[72] },
                LogfileHeader = new TRACE_LOGFILE_HEADER { TimeZone = new byte[172] },
            };
            _traceHandle = OpenTraceW(ref log);
            if (_traceHandle == 0 || _traceHandle == ulong.MaxValue || _traceHandle == 0xFFFFFFFFUL)
            {
                _traceHandle = ulong.MaxValue;
                Cleanup();
                return;
            }

            _thread = new Thread(ProcessLoop) { IsBackground = true, Name = "FpsReader" };
            _thread.Start();
        }

        private void InitPropsBuffer(bool forStart)
        {
            for (int i = 0; i < PropsBufferBytes; i += 8) Marshal.WriteInt64(_props, i, 0);
            Marshal.WriteInt32(_props, 0, PropsBufferBytes);                 // Wnode.BufferSize
            if (forStart)
            {
                Marshal.WriteInt32(_props, 40, 2);                           // Wnode.ClientContext = system time
                Marshal.WriteInt32(_props, 44, unchecked((int)WNODE_FLAG_TRACED_GUID)); // Wnode.Flags
                Marshal.WriteInt32(_props, 64, unchecked((int)(EVENT_TRACE_REAL_TIME_MODE | EVENT_TRACE_NO_PER_PROCESSOR_BUFFERING)));
            }
            Marshal.WriteInt32(_props, LogFileNameOffsetField, 0);           // LogFileNameOffset
            Marshal.WriteInt32(_props, LoggerNameOffsetField, PropsSize);    // LoggerNameOffset
        }

        private int StartSession()
        {
            InitPropsBuffer(forStart: true);
            int err = StartTraceW(out _sessionHandle, _sessionName, _props);
            if (err != 0) _sessionHandle = 0;
            return err;
        }

        private void StopByName()
        {
            try
            {
                InitPropsBuffer(forStart: false);
                ControlTraceW(0, _sessionName, _props, EVENT_TRACE_CONTROL_STOP);
            }
            catch { }
        }

        private void ProcessLoop()
        {
            try
            {
                var handles = new[] { _traceHandle };
                ProcessTrace(handles, 1, IntPtr.Zero, IntPtr.Zero);   // blocks until the session stops
            }
            catch { }
            finally
            {
                GC.KeepAlive(_callback);
                GC.KeepAlive(this);
            }
        }

        private void OnEvent(IntPtr record)
        {
            try
            {
                if (Volatile.Read(ref _disposed) != 0 || record == IntPtr.Zero) return;

                int pid = Marshal.ReadInt32(record, 12);
                if (pid <= 0 || pid == _ownPid) return;

                ushort id = (ushort)Marshal.ReadInt16(record, 40);
                if (id != DxgiPresentStart && id != D3D9PresentStart) return;

                var provider = ReadGuid(record, 24);
                bool present = (provider == DxgiGuid && id == DxgiPresentStart)
                            || (provider == D3D9Guid && id == D3D9PresentStart);
                if (!present) return;

                long nowTick = Stopwatch.GetTimestamp();
                if (!_fgChecked || nowTick - _fgCheckedTick >= FgCheckIntervalTicks)
                {
                    _fgChecked = true;
                    _fgCheckedTick = nowTick;
                    _fgPid = GetForegroundPid();
                }
                if (pid != _fgPid) return;

                long ts = Marshal.ReadInt64(record, 16);
                lock (_lock)
                {
                    if (_framePid != pid) { _frames.Clear(); _framePid = pid; }
                    _frames.Enqueue(ts);
                    while (_frames.Count > 0 && ts - _frames.Peek() > TicksPerSecond * 3 / 2)
                        _frames.Dequeue();
                }
            }
            catch { }
        }

        private static Guid ReadGuid(IntPtr p, int offset)
        {
            var b = new byte[16];
            Marshal.Copy(IntPtr.Add(p, offset), b, 0, 16);
            return new Guid(b);
        }

        private int GetForegroundPid()
        {
            try
            {
                IntPtr hwnd = GetForegroundWindow();
                if (hwnd == IntPtr.Zero) return 0;
                uint pid;
                GetWindowThreadProcessId(hwnd, out pid);
                return (int)pid == _ownPid ? 0 : (int)pid;
            }
            catch { return 0; }
        }

        private void Cleanup()
        {
            lock (_lifecycleLock)
            {
                try
                {
                    if (_props != IntPtr.Zero && _sessionHandle != 0)
                    {
                        InitPropsBuffer(forStart: false);
                        ControlTraceW(_sessionHandle, null, _props, EVENT_TRACE_CONTROL_STOP);
                        _sessionHandle = 0;
                    }
                }
                catch { _sessionHandle = 0; }
                try
                {
                    if (_traceHandle != ulong.MaxValue) { CloseTrace(_traceHandle); _traceHandle = ulong.MaxValue; }
                }
                catch { _traceHandle = ulong.MaxValue; }
                FreePropsIfSafe();
            }
        }

        private void FreePropsIfSafe()
        {
            if (_props != IntPtr.Zero && (_thread == null || !_thread.IsAlive))
            {
                Marshal.FreeHGlobal(_props);
                _props = IntPtr.Zero;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Cleanup();
            try { _thread?.Join(1000); } catch { }
            lock (_lifecycleLock) { FreePropsIfSafe(); }
        }

        // ── P/Invoke ──────────────────────────────────────────────────────
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void EventRecordCallbackDelegate(IntPtr eventRecord);

        [StructLayout(LayoutKind.Sequential)]
        private struct TRACE_LOGFILE_HEADER
        {
            public uint BufferSize, Version, ProviderVersion, NumberOfProcessors;
            public long EndTime;
            public uint TimerResolution, MaximumFileSize, LogFileMode, BuffersWritten;
            public uint G0, G1, G2, G3;                       // LogInstanceGuid union (16 bytes)
            public IntPtr LoggerName, LogFileName;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 172)] public byte[] TimeZone;
            public long BootTime, PerfFreq, StartTime;
            public uint ReservedFlags, BuffersLost;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct EVENT_TRACE
        {
            // EVENT_TRACE_HEADER (48) + InstanceId/ParentInstanceId (8) + ParentGuid (16) + MofData/Length/ClientContext
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 72)] public byte[] HeaderAndInstance;
            public IntPtr MofData;
            public uint MofLength, ClientContext;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct EVENT_TRACE_LOGFILE
        {
            public string LogFileName;
            public string LoggerName;
            public long CurrentTime;
            public uint BuffersRead;
            public uint ProcessTraceMode;
            public EVENT_TRACE CurrentEvent;
            public TRACE_LOGFILE_HEADER LogfileHeader;
            public IntPtr BufferCallback;
            public uint BufferSize, Filled, EventsLost;
            public IntPtr EventRecordCallback;
            public uint IsKernelTrace;
            public IntPtr Context;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int StartTraceW(out ulong handle, string name, IntPtr props);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int ControlTraceW(ulong handle, string name, IntPtr props, uint control);

        [DllImport("advapi32.dll")]
        private static extern int EnableTraceEx2(ulong handle, ref Guid provider, uint controlCode, byte level,
            ulong matchAnyKeyword, ulong matchAllKeyword, uint timeout, IntPtr enableParameters);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern ulong OpenTraceW(ref EVENT_TRACE_LOGFILE logfile);

        [DllImport("advapi32.dll")]
        private static extern int ProcessTrace([In] ulong[] handles, uint count, IntPtr start, IntPtr end);

        [DllImport("advapi32.dll")]
        private static extern int CloseTrace(ulong handle);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    }
}
