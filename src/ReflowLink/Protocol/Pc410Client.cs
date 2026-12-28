// ReflowLink
// Copyright (c) 2026 Marius Sumutiu. All rights reserved.

using System;
using System.Diagnostics;
using System.Threading;

namespace ReflowLink.Protocol {
    public enum TrafficKind { Tx, Rx, Info, Error }

    public sealed class TrafficEntry {
        public DateTime Time;
        public TrafficKind Kind;
        public byte[] Bytes;
        public string Text;
        /// <summary>True for background telemetry polling (can be hidden in the console).</summary>
        public bool IsPoll;
    }

    /// <summary>
    /// Thread-safe request/response client for a single PC410 controller.
    /// All bus access goes through <see cref="SyncRoot"/>; lock it to run several requests back-to-back.
    /// On a shared port, <see cref="SyncRoot"/> is the port's lock, common to every controller on it.
    /// </summary>
    public sealed class Pc410Client(ITransport transport, int address) : IDisposable {
        // Controllers sharing a serial port (different addresses) share one lock, so their requests don't interleave.
        private readonly object _sync = transport is SharedSerialTransport shared ? shared.BusLock : new object();
        private readonly byte[] _rx = new byte[256];
        private volatile bool _closing;
        [ThreadStatic] private static bool _pollContext, _stopContext;
        // The buses that an operation on two controllers holds: a Stop for either one must cut it short.
        [ThreadStatic] private static BusWaiters[] _held;

        public ITransport Transport { get; } = transport ?? throw new ArgumentNullException(nameof(transport));
        public int Address { get; set; } = address;
        public int ResponseTimeoutMs { get; set; } = 500;
        public int Retries { get; set; } = 2;
        /// <summary>Wire time per byte (ms) added to the response timeout; 10 bits per byte at the configured baud.</summary>
        public double TransmitMsPerByte { get; set; }
        public object SyncRoot => _sync;

        // Shared with the other controller on a shared port: a Stop for one must also cut the other's poll short.
        private readonly BusWaiters _waiting = transport is SharedSerialTransport sharedPort ? sharedPort.Waiters : new BusWaiters();

        /// <summary>
        /// True while a command (Stop, a write, a read the user asked for) waits for the bus. The background poll then
        /// skips its optional readings, so the command goes out sooner. On a shared port this counts the commands for
        /// every controller on it.
        /// </summary>
        public bool CommandWaiting => Volatile.Read(ref _waiting.Count) > 0;

        /// <summary>Announces a command that's about to wait for <see cref="SyncRoot"/>; dispose once it has the lock.</summary>
        public IDisposable WaitingForBus() {
            Interlocked.Increment(ref _waiting.Count);
            return new Scope(() => Interlocked.Decrement(ref _waiting.Count));
        }

        // ------------------------------------------------------------------ Stop goes first

        /// <summary>
        /// Announces a Stop (or switching the bed off) for this bus. From now until it's disposed, everything else that uses
        /// the bus gives way at its next request, between two attempts of the same one too, instead of finishing first.
        /// </summary>
        public IDisposable AnnounceStop() {
            Interlocked.Increment(ref _waiting.Stops);
            var command = WaitingForBus();
            return new Scope(() => {
                Interlocked.Decrement(ref _waiting.Stops);
                command.Dispose();
            });
        }

        /// <summary>Requests made on this thread belong to a Stop: they aren't held back by it.</summary>
        public static IDisposable StopContext() {
            bool prev = _stopContext;
            _stopContext = true;
            return new Scope(() => _stopContext = prev);
        }

        /// <summary>This thread holds both controllers' buses: it gives way to a Stop for either one.</summary>
        public static IDisposable Holding(Pc410Client a, Pc410Client b) {
            var prev = _held;
            _held = [a._waiting, b._waiting];
            return new Scope(() => _held = prev);
        }

        /// <summary>
        /// The connection is being closed: nothing more is asked, so whoever still uses it is done after the current request
        /// (closing the port ends that one too, unless another controller shares it).
        /// </summary>
        public void Abandon() => _closing = true;

        /// <summary>
        /// Checked before each attempt. Throws an <see cref="OperationCanceledException"/>, which isn't a
        /// <see cref="Pc410Exception"/>: nobody may take it for a missing parameter or a bad line.
        /// </summary>
        private void GiveWay() {
            if (_closing) throw new OperationCanceledException("The connection was closed.");
            if (_stopContext) return;
            if (StopWaiting(_waiting) || (_held != null && Array.Exists(_held, StopWaiting))) throw new OperationCanceledException("Interrupted by Stop.");
        }

        private static bool StopWaiting(BusWaiters bus) => Volatile.Read(ref bus.Stops) > 0;

        public event Action<TrafficEntry> Traffic;

        /// <summary>Marks traffic generated on the current thread as background polling.</summary>
        public static IDisposable PollScope() {
            bool prev = _pollContext;
            _pollContext = true;
            return new Scope(() => _pollContext = prev);
        }

        private sealed class Scope(Action a) : IDisposable {
            private Action _a = a;

            public void Dispose() { _a?.Invoke(); _a = null; }
        }

        // ------------------------------------------------------------------ public API

        public string Read(string mnemonic) => Read(mnemonic, Retries);

        /// <summary>
        /// Reads a value the poll can do without (setpoint, output, step, status, IN2, A2): asked once, without retries,
        /// so a parameter that doesn't answer costs one timeout instead of one per attempt.
        /// </summary>
        public string ReadOptional(string mnemonic) => Read(mnemonic, 0);

        private string Read(string mnemonic, int retries) {
            lock (_sync) {
                Pc410Exception last = null;
                var first = Stopwatch.StartNew();
                for (int attempt = 0; attempt <= retries; attempt++) {
                    GiveWay();
                    long sent = first.ElapsedMilliseconds;
                    try {
                        string data = ReadOnce(mnemonic);
                        if (attempt > 0) Settle(sent);
                        return data;
                    } catch (Pc410NakException) {
                        Log(TrafficKind.Error, null, $"Read {mnemonic}: rejected by controller");
                        throw new Pc410NakException($"Controller rejected a read of '{mnemonic}' (parameter not supported?).");
                    } catch (Pc410Exception ex) {
                        last = ex;
                        Log(TrafficKind.Error, null, $"Read {mnemonic}: {ex.Message}" + (attempt < retries ? " Retrying." : ""));
                        if (attempt < retries) Thread.Sleep(40);
                    } catch (Exception ex) when (Pc410PortException.IsPortError(ex)) {
                        // The port itself failed: retrying won't help, and callers handle it like any controller error.
                        Log(TrafficKind.Error, null, $"Read {mnemonic}: serial port error: {ex.Message}");
                        throw new Pc410PortException(ex);
                    }
                }
                if (retries > 0) Settle(100);
                throw last;
            }
        }

        public void Write(string mnemonic, string data) {
            lock (_sync) {
                Pc410Exception last = null;
                bool unanswered = false;
                var first = Stopwatch.StartNew();
                for (int attempt = 0; attempt <= Retries; attempt++) {
                    GiveWay();
                    long sent = first.ElapsedMilliseconds;
                    try {
                        WriteOnce(mnemonic, data);
                        if (unanswered) Settle(sent);
                        return;
                    } catch (Pc410NakException) {
                        // A frame that was damaged on the way gets a NAK as well, so it's only taken for a refusal when every
                        // attempt gets one. Giving up on the first could leave a heater running that was told to stop.
                        last = new Pc410NakException($"Controller rejected {mnemonic} = {data}.");
                        Log(TrafficKind.Error, null, $"Write {mnemonic}={data}: rejected (NAK)." + (attempt < Retries ? " Retrying." : ""));
                    } catch (Pc410Exception ex) {
                        last = ex;
                        unanswered = true;
                        Log(TrafficKind.Error, null, $"Write {mnemonic}={data}: {ex.Message}" + (attempt < Retries ? " Retrying." : ""));
                    } catch (Exception ex) when (Pc410PortException.IsPortError(ex)) {
                        Log(TrafficKind.Error, null, $"Write {mnemonic}={data}: serial port error: {ex.Message}");
                        throw new Pc410PortException(ex);
                    }
                    if (attempt < Retries) Thread.Sleep(40);
                }
                if (unanswered) Settle(100);
                throw last;
            }
        }

        /// <summary>
        /// After a request that wasn't answered in time: waits for the line to go quiet, so that an answer that's only late
        /// isn't taken for the one to the next command. (An ACK doesn't say what it's for, and no reply says which controller
        /// it's from.) A Stop doesn't wait for this: it asks the controller afterwards whether it worked.
        /// </summary>
        /// <param name="ms">
        /// How much later than now another answer can come: if the one just received was the first attempt's, the last
        /// attempt's follows after the time between the two.
        /// </param>
        private void Settle(long ms) {
            var quiet = Stopwatch.StartNew();
            var all = Stopwatch.StartNew();
            try {
                while (quiet.ElapsedMilliseconds < ms + 50 && all.ElapsedMilliseconds < 5000 && !_closing && !StopWaiting(_waiting))
                    if (Transport.ReadByte(20) >= 0) quiet.Restart();
            } catch (Exception ex) when (Pc410PortException.IsPortError(ex)) { }
        }

        public double ReadNumber(string mnemonic) => ParseNumber(mnemonic, Read(mnemonic));

        /// <summary>A number the poll can do without: asked once (see <see cref="ReadOptional"/>).</summary>
        public double ReadOptionalNumber(string mnemonic) => ParseNumber(mnemonic, ReadOptional(mnemonic));

        private static double ParseNumber(string mnemonic, string d) {
            if (!Pc410Protocol.TryParseNumber(d, out double v))
                throw new Pc410FrameException($"'{mnemonic}' returned a non-numeric value '{d}'.");
            return v;
        }

        public int ReadHexWord(string mnemonic) => ParseHexWord(mnemonic, Read(mnemonic));

        /// <summary>A status word the poll can do without: asked once (see <see cref="ReadOptional"/>).</summary>
        public int ReadOptionalHexWord(string mnemonic) => ParseHexWord(mnemonic, ReadOptional(mnemonic));

        private static int ParseHexWord(string mnemonic, string d) {
            if (Pc410Protocol.TryParseHexWord(d, out int v)) return v;
            if (Pc410Protocol.TryParseNumber(d, out double dv)) return (int)dv;
            throw new Pc410FrameException($"'{mnemonic}' returned an invalid status word '{d}'.");
        }

        public void WriteNumber(string mnemonic, double value, int maxDecimals = 2) =>
            Write(mnemonic, Pc410Protocol.FormatNumber(value, maxDecimals));

        public void WriteInteger(string mnemonic, double value) =>
            Write(mnemonic, Pc410Protocol.FormatInteger(value));

        public void WriteHexWord(string mnemonic, int value) =>
            Write(mnemonic, Pc410Protocol.FormatHexWord(value));

        /// <summary>A single attempt that waits only briefly for the answer. False when it wasn't confirmed.</summary>
        public bool TryWriteHexWord(string mnemonic, int value) {
            string data = Pc410Protocol.FormatHexWord(value);
            lock (_sync) {
                GiveWay();
                try {
                    WriteOnce(mnemonic, data, Math.Min(ResponseTimeoutMs, 300));
                    return true;
                } catch (Exception ex) when (ex is Pc410Exception || Pc410PortException.IsPortError(ex)) {
                    Log(TrafficKind.Error, null, $"Write {mnemonic}={data}: {ex.Message}");
                    return false;
                }
            }
        }

        // ------------------------------------------------------------------ transactions

        private string ReadOnce(string mnemonic) {
            var frame = Pc410Protocol.BuildReadFrame(Address, mnemonic);
            Transport.DiscardInput();
            Log(TrafficKind.Tx, frame, null);
            Transport.Write(frame);

            int count = 0;
            int echoToSkip = 0;
            int timeout = ResponseTimeoutMs + (int)Math.Ceiling(frame.Length * TransmitMsPerByte);
            var sw = Stopwatch.StartNew();
            while (true) {
                int remaining = timeout - (int)sw.ElapsedMilliseconds;
                if (remaining <= 0) break;
                int b = Transport.ReadByte(remaining);
                if (b < 0) break;
                if (count < _rx.Length) _rx[count++] = (byte)b;

                // Half-duplex RS485 adapters may echo our own request back; skip it.
                if (count == 1 && b == Pc410Protocol.EOT) echoToSkip = frame.Length;
                if (echoToSkip > 0) { echoToSkip--; if (echoToSkip == 0) count = 0; continue; }
                if (count == 1 && b == Pc410Protocol.NAK) { Log(TrafficKind.Rx, Slice(_rx, 0, 1), null); throw new Pc410NakException("NAK"); }

                int len = Pc410Protocol.FindCompleteReadResponse(_rx, count, out int skip);
                if (len > 0) {
                    Log(TrafficKind.Rx, Slice(_rx, skip, len), null);
                    return Pc410Protocol.ParseReadResponse(_rx, skip, len, mnemonic);
                }
            }
            if (count > 0) {
                Log(TrafficKind.Rx, Slice(_rx, 0, count), null);
                throw new Pc410FrameException("Incomplete reply from controller.");
            }
            throw new Pc410TimeoutException($"No reply (address {Address:00}).");
        }

        private void WriteOnce(string mnemonic, string data, int? timeoutMs = null) {
            var frame = Pc410Protocol.BuildWriteFrame(Address, mnemonic, data);
            Transport.DiscardInput();
            Log(TrafficKind.Tx, frame, null);
            Transport.Write(frame);

            int count = 0;
            int echoToSkip = 0;
            int timeout = (timeoutMs ?? ResponseTimeoutMs) + (int)Math.Ceiling(frame.Length * TransmitMsPerByte);
            var sw = Stopwatch.StartNew();
            while (true) {
                int remaining = timeout - (int)sw.ElapsedMilliseconds;
                if (remaining <= 0) break;
                int b = Transport.ReadByte(remaining);
                if (b < 0) break;
                if (count < _rx.Length) _rx[count++] = (byte)b;

                // Half-duplex RS485 adapters may echo our own frame back; skip it. (With nothing after it, there was no reply.)
                if (count == 1 && b == Pc410Protocol.EOT) echoToSkip = frame.Length;
                if (echoToSkip > 0) { echoToSkip--; if (echoToSkip == 0) count = 0; continue; }

                if (b == Pc410Protocol.ACK) { Log(TrafficKind.Rx, Slice(_rx, count - 1, 1), null); return; }
                if (b == Pc410Protocol.NAK) { Log(TrafficKind.Rx, Slice(_rx, count - 1, 1), null); throw new Pc410NakException("NAK"); }
            }
            if (count > 0) {
                Log(TrafficKind.Rx, Slice(_rx, 0, count), null);
                throw new Pc410FrameException("Unexpected reply to write.");
            }
            throw new Pc410TimeoutException($"No acknowledgement (address {Address:00}).");
        }

        private static byte[] Slice(byte[] src, int offset, int len) {
            var r = new byte[len];
            Buffer.BlockCopy(src, offset, r, 0, len);
            return r;
        }

        private void Log(TrafficKind kind, byte[] bytes, string text) {
            var h = Traffic;
            if (h == null) return;
            try { h(new TrafficEntry { Time = DateTime.Now, Kind = kind, Bytes = bytes, Text = text, IsPoll = _pollContext }); } catch { /* never let logging break the bus */ }
        }

        public void Dispose() => Transport.Dispose();
    }
}
