// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Threading;
using System.Threading.Tasks;
using ReflowLink.Model;
using ReflowLink.Protocol;

namespace ReflowLink.Services {
    public enum LinkStatus { Disconnected, Connecting, Connected, NoResponse }

    /// <summary>
    /// Owns the connection and the background telemetry poller.
    /// Events are raised on the UI thread (the synchronization context that created the service).
    /// </summary>
    public sealed class DeviceService : IDisposable {
        private readonly SynchronizationContext _ui;
        private Pc410Client _client;
        private Pc410Device _device;
        private Thread _pollThread;
        private PollSession _session;
        private readonly AutoResetEvent _wake = new(false);

        /// <summary>Stop flag owned by one connection, so a late poller can never mix with a new session.</summary>
        private sealed class PollSession {
            public volatile bool Running = true;
            public Pc410Device Device;
        }
        private ProgramState _lastState = ProgramState.Unknown;

        public DeviceService() {
            _ui = SynchronizationContext.Current ?? new SynchronizationContext();
        }

        public LinkStatus State { get; private set; } = LinkStatus.Disconnected;
        public string LinkName { get; private set; } = "";
        public bool IsSimulator { get; private set; }
        public int Address { get; private set; }
        public Telemetry Last { get; private set; }
        public int? ActivePattern { get; private set; }
        /// <summary>Setpoint limits (LS / HS) read from the controller when connecting; unknown if not reported.</summary>
        public SetpointLimits ControllerLimits { get; private set; }
        public string LastError { get; private set; } = "";
        public int PollIntervalMs { get; set; } = 500;
        /// <summary>
        /// Longest time between readings, whatever <see cref="PollIntervalMs"/> says: what ReflowLink regulates itself (the
        /// bed of a single PC410) is only switched when a reading arrives.
        /// </summary>
        public int LongestPollIntervalMs { get; set; } = int.MaxValue;

        private volatile bool _readIn2, _readAlarm2;

        /// <summary>Also poll the second input IN2 (P2): the bed with a single PC410, or an informative reading.</summary>
        public bool ReadIn2 { get => _readIn2; set => _readIn2 = value; }

        /// <summary>Also poll alarm 2 (A2), which switches OUT2 with a single PC410.</summary>
        public bool ReadAlarm2 { get => _readAlarm2; set => _readAlarm2 = value; }

        /// <summary>Process-time multiplier: the simulator can run faster than real time.</summary>
        public double TimeScale { get; private set; } = 1;

        public bool IsConnected => State is LinkStatus.Connected or LinkStatus.NoResponse;

        /// <summary>Serial port of the connection (also remembered for a simulator, which doesn't use it).</summary>
        public string PortName { get; private set; } = "";

        /// <summary>Connected (not to a simulator) through this port to this address, whatever the settings say by now.</summary>
        public bool IsConnectedAt(string portName, int address) =>
            IsConnected && !IsSimulator && Address == address && string.Equals(PortName, portName, StringComparison.OrdinalIgnoreCase);

        public event EventHandler StateChanged;
        public event Action<Telemetry> TelemetryReceived;
        public event Action<TrafficEntry> Traffic;
        public event Action<ProgramState, ProgramState> ProgramStateChanged;

        /// <summary>Makes the simulator for a connection. (Replaced by tests that connect again to a controller that kept running.)</summary>
        internal Func<ConnectionOptions, SimulatedPc410> NewSimulator { get; set; } =
            s => new SimulatedPc410(s.Address, s.SimulatorSpeed, s.Units, s.SimulatorLimit);

        public async Task ConnectAsync(ConnectionOptions s) {
            if (IsConnected || State == LinkStatus.Connecting) return;
            _units = s.Units;
            SetState(LinkStatus.Connecting);
            try {
                ITransport transport;
                if (s.UseSimulator) {
                    transport = NewSimulator(s);
                } else {
                    if (string.IsNullOrWhiteSpace(s.PortName)) throw new InvalidOperationException("Select a serial port first.");
                    // Shared: a second PC410 may sit on the same port at another address.
                    transport = SharedSerialTransport.Acquire(new SerialSettings {
                        PortName = s.PortName,
                        BaudRate = s.BaudRate,
                        DataBits = 7,
                        Parity = Parity.Even,
                        StopBits = StopBits.One,
                        DtrEnable = s.DtrEnable,
                        RtsEnable = s.RtsEnable,
                    });
                }

                var client = new Pc410Client(transport, s.Address) {
                    ResponseTimeoutMs = s.ResponseTimeoutMs,
                    Retries = s.Retries,
                    // Writes are buffered: allow for the time the request itself takes on the wire (10 bits per byte).
                    TransmitMsPerByte = s.UseSimulator ? 0 : 10000.0 / Math.Max(300, s.BaudRate),
                };
                client.Traffic += OnTraffic;
                var device = new Pc410Device(client) { Units = s.Units };

                int? pattern = null;
                SetpointLimits limits = default;
                try {
                    await Task.Run(() => {
                        transport.Open();
                        device.Probe();
                        try { pattern = device.ReadPattern(); } catch (Pc410Exception) { }
                        limits = device.ReadSetpointLimits();
                    }).ConfigureAwait(true);
                } catch (Exception) {
                    client.Traffic -= OnTraffic;
                    client.Dispose();
                    throw;
                }

                _client = client;
                _device = device;
                device.Units = _units;
                LinkName = transport.Name;
                IsSimulator = s.UseSimulator;
                TimeScale = s.UseSimulator ? Math.Max(1, s.SimulatorSpeed) : 1;
                Address = s.Address;
                PortName = s.PortName;
                ActivePattern = pattern;
                ControllerLimits = limits;
                // Keep the limits current: every profile write and start check reads them again.
                device.LimitsRead += l => Post(() => {
                    if (_device != device) return;
                    ControllerLimits = l;
                    StateChanged?.Invoke(this, EventArgs.Empty);
                });
                PollIntervalMs = s.PollIntervalMs;
                _lastState = ProgramState.Unknown;
                _lastFull = null;
                LastError = "";
                SetState(LinkStatus.Connected);
                StartPolling(device);
            } catch (Exception ex) {
                LastError = Describe(ex);
                SetState(LinkStatus.Disconnected);
                throw new InvalidOperationException(LastError, ex);
            }
        }

        public static string Describe(Exception ex) {
            if (ex is NamedControllerException named) return $"{named.ControllerName}: {Describe(named.InnerException)}";
            if (ex is Pc410PortException)
                return ex.Message + " Check the USB adapter, then disconnect and connect again (both controllers, if they share this port).";
            if (ex is Pc410TimeoutException)
                return "The controller did not answer. Check the cable, COM port, baud rate (the PC410 uses 7E1) and the device address.";
            if (ex is UnauthorizedAccessException)
                return "The serial port is in use by another program (close any other station software or terminal using it).";
            if (ex is IOException) return "Serial port error: " + ex.Message;
            return ex.Message;
        }

        public void Disconnect() {
            var c = _client;
            _client = null;
            _device = null;
            StopPolling(c);
            if (c != null) {
                c.Traffic -= OnTraffic;
                try { c.Dispose(); } catch { }
            }
            Last = null;
            ActivePattern = null;
            ControllerLimits = default;
            _lastState = ProgramState.Unknown;
            _lastFull = null;
            _lastStateTime = DateTime.MinValue;
            SetState(LinkStatus.Disconnected);
        }

        /// <summary>Runs an exclusive operation on the bus (polling pauses between requests while it runs).</summary>
        public Task<T> RunAsync<T>(Func<Pc410Device, T> op) {
            var d = _device ?? throw new InvalidOperationException("Not connected.");
            return Task.Run(() => {
                // Tells the poll a command is waiting, so it skips its remaining readings and frees the bus sooner.
                var waiting = d.Client.WaitingForBus();
                lock (d.Client.SyncRoot) {
                    waiting.Dispose();
                    return op(d);
                }
            });
        }

        public Task RunAsync(Action<Pc410Device> op) => RunAsync<bool>(d => { op(d); return true; });

        /// <summary>Like <see cref="RunAsync{T}"/>, for a request nobody waits for: polls aren't cut short for it.</summary>
        public Task<T> RunInBackgroundAsync<T>(Func<Pc410Device, T> op) {
            var d = _device ?? throw new InvalidOperationException("Not connected.");
            return Task.Run(() => { lock (d.Client.SyncRoot) return op(d); });
        }

        /// <summary>
        /// Runs a Stop, or switches the bed off: from this moment everything else that uses the bus gives way at its next
        /// request, instead of finishing first.
        /// </summary>
        public Task<T> RunStopAsync<T>(Func<Pc410Device, T> op) {
            var d = _device ?? throw new InvalidOperationException("Not connected.");
            var announced = d.Client.AnnounceStop();
            return Task.Run(() => {
                try {
                    using var context = Pc410Client.StopContext();
                    lock (d.Client.SyncRoot) return op(d);
                } finally {
                    announced.Dispose();
                }
            });
        }

        public Task RunStopAsync(Action<Pc410Device> op) => RunStopAsync<bool>(d => { op(d); return true; });

        /// <summary>
        /// Runs an operation on two controllers with both locked on the same thread (the first one first). Monitor locks
        /// belong to a thread, so nesting two <see cref="RunAsync{T}"/> calls could deadlock.
        /// </summary>
        public static Task<T> RunBothAsync<T>(DeviceService first, DeviceService second, Func<Pc410Device, Pc410Device, T> op) {
            var a = first._device ?? throw new InvalidOperationException("Not connected.");
            var b = second?._device;
            if (second != null && b == null) throw new InvalidOperationException("Not connected.");
            return Task.Run(() => {
                using var held = b == null ? null : Pc410Client.Holding(a.Client, b.Client);
                var waitingA = a.Client.WaitingForBus();
                var waitingB = b?.Client.WaitingForBus();
                try {
                    lock (a.Client.SyncRoot) {
                        waitingA.Dispose();
                        if (b == null) return op(a, null);
                        lock (b.Client.SyncRoot) {
                            waitingB.Dispose();
                            return op(a, b);
                        }
                    }
                } finally {
                    waitingA.Dispose();
                    waitingB?.Dispose();
                }
            });
        }

        /// <summary>
        /// Applies new controller units (station changed while connected). An operation that's running finishes with the
        /// units it started with, so this doesn't have to wait for it (it would freeze the window, Stop included).
        /// </summary>
        public void SetUnits(ControllerUnits units) {
            _units = units; // also for a connection that's being made right now
            _device?.Units = units;
        }

        private ControllerUnits _units;

        public void PollNow() {
            try { _wake.Set(); } catch (ObjectDisposedException) { }
        }

        public void NotePattern(int pattern) {
            ActivePattern = pattern;
            Post(() => StateChanged?.Invoke(this, EventArgs.Empty));
        }

        // ------------------------------------------------------------------ polling

        private void StartPolling(Pc410Device device) {
            var session = new PollSession { Device = device };
            _session = session;
            _pollThread = new Thread(() => PollLoop(session)) { IsBackground = true, Name = "PC410 poller" };
            _pollThread.Start();
        }

        private void StopPolling(Pc410Client client) {
            var s = _session;
            _session = null;
            s?.Running = false;
            try { _wake.Set(); } catch (ObjectDisposedException) { }
            // Closing the port ends a read that's waiting. A port shared with the other controller stays open: that read then runs
            // out by itself, and nothing more is asked after it.
            client?.Abandon();
            try { client?.Transport.Close(); } catch { }
            var t = _pollThread;
            _pollThread = null;
            if (t != null && t != Thread.CurrentThread) t.Join(10000);
        }

        private void PollLoop(PollSession session) {
            int failures = 0;
            int cycle = 0;
            var sw = new Stopwatch();
            var dev = session.Device;
            while (session.Running) {
                sw.Restart();
                try {
                    Telemetry t;
                    using (Pc410Client.PollScope()) {
                        bool wantPattern = cycle % 10 == 0;
                        t = dev.ReadTelemetry(wantPattern, _readIn2, _readAlarm2);
                        if (!wantPattern && t.State == ProgramState.Running && _lastState != ProgramState.Running && _lastState != ProgramState.Hold) {
                            try { t.Pattern = dev.ReadPattern(); } catch (Pc410Exception) { }
                        }
                    }
                    failures = 0;
                    cycle++;
                    if (session.Running) Post(() => { if (session.Running) Deliver(t); });
                } catch (OperationCanceledException) {
                    // Gave way to a Stop before it had a reading: that says nothing about the link.
                } catch (Exception ex) {
                    if (!session.Running) break;
                    failures++;
                    if (failures >= 2) {
                        string msg = Describe(ex);
                        Post(() => { if (!session.Running) return; LastError = msg; SetState(LinkStatus.NoResponse); });
                    }
                }
                if (!session.Running) break;
                // For a simulator that runs faster, the longest time is that much shorter.
                int wait = Math.Min(PollIntervalMs, (int)(LongestPollIntervalMs / TimeScale)) - (int)sw.ElapsedMilliseconds;
                try { _wake.WaitOne(Math.Max(failures > 0 ? 400 : 30, wait)); } catch (ObjectDisposedException) { break; }
            }
        }

        /// <summary>The program state that was read last; unknown until the first one of a connection.</summary>
        public ProgramState Program => _lastState;

        private Telemetry _lastFull;
        private DateTime _lastStateTime = DateTime.MinValue;

        private void Deliver(Telemetry t) {
            // A poll cut short for a command has PV only: show the rest of the last complete poll (up to 3 s old) rather
            // than gaps. IN2 and A2 aren't copied: the bed control judges those by their own age.
            if (t.Partial && _lastFull != null && (t.Time - _lastFull.Time).TotalSeconds <= 3) {
                t.Sp ??= _lastFull.Sp;
                t.Op ??= _lastFull.Op;
                t.StatusWord ??= _lastFull.StatusWord;
                t.Segment ??= _lastFull.Segment;
            } else if (!t.Partial) {
                _lastFull = t;
            }
            if (t.State != ProgramState.Unknown) {
                _lastStateTime = t.Time;
            } else if (t.Partial && (t.Time - _lastStateTime).TotalSeconds <= 3) {
                // From the last poll that read it, which can be a shortened one: the last complete poll may be from before
                // the program started, and its "idle" would look like the end of the run.
                t.State = _lastState;
                t.OldState = true;
            }
            Last = t;
            if (t.Pattern.HasValue) ActivePattern = t.Pattern;
            if (State != LinkStatus.Connected) { LastError = ""; SetState(LinkStatus.Connected); }
            TelemetryReceived?.Invoke(t);
            if (t.State != ProgramState.Unknown && t.State != _lastState) {
                var prev = _lastState;
                _lastState = t.State;
                ProgramStateChanged?.Invoke(prev, t.State);
            }
        }

        private void OnTraffic(TrafficEntry e) => Post(() => Traffic?.Invoke(e));

        private void SetState(LinkStatus s) {
            State = s;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        private void Post(Action a) => _ui.Post(_ => a(), null);

        public void Dispose() {
            Disconnect();
            // _wake is intentionally not disposed: a poller that outlived Join could still touch it.
        }
    }
}
