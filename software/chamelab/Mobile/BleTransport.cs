using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using ChameLab.Transport;
using Plugin.BLE;
using Plugin.BLE.Abstractions;
using Plugin.BLE.Abstractions.Contracts;
using Plugin.BLE.Abstractions.EventArgs;
using ChameLab.Localization;

namespace ChameLab.Mobile;

/// <summary>
/// Well-known Nordic UART Service (NUS) UUIDs. The Chameleon firmware exposes
/// its command channel over NUS when connected via BLE.
/// </summary>
internal static class NordicUart
{
    public static readonly Guid Service = new("6E400001-B5A3-F393-E0A9-E50E24DCCA9E");
    /// <summary>Central → peripheral (write).</summary>
    public static readonly Guid Rx = new("6E400002-B5A3-F393-E0A9-E50E24DCCA9E");
    /// <summary>Peripheral → central (notify).</summary>
    public static readonly Guid Tx = new("6E400003-B5A3-F393-E0A9-E50E24DCCA9E");
}

/// <summary>
/// BLE transport over the Nordic UART Service, for Android and iOS. Notifications
/// on the TX characteristic are buffered into a channel that <see cref="ReadAsync"/>
/// drains; <see cref="WriteAsync"/> chunks frames to the negotiated MTU on RX.
/// </summary>
public sealed class BleTransport : ITransport
{
    internal const int MaxRequestedMtu = 247;
    internal const int MaxMtuPayload = MaxRequestedMtu - 3;

    private static readonly TimeSpan DefaultScanWaitTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultGattTimeout = TimeSpan.FromSeconds(10);
    // Enabling notifications may wait for the system pairing dialog when BLE pairing is on.
    private static readonly TimeSpan DefaultStartUpdatesTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan DefaultMtuTimeout = TimeSpan.FromSeconds(3);

    private readonly IAdapter _adapter;
    private readonly Guid deviceId;
    private readonly string displayName;
    private readonly Action<IDevice> _releaseNative;
    private readonly IDevice? _discoveredDevice;
    private readonly Func<CancellationToken, Task> _waitForScan;
    private readonly bool _isApple;
    private readonly TimeSpan _scanWaitTimeout, _connectTimeout, _gattTimeout, _startUpdatesTimeout, _mtuTimeout;

    public BleTransport(Guid deviceId, string displayName)
        : this(deviceId, displayName, CrossBluetoothLE.Current.Adapter) { }

    internal BleTransport(
        Guid deviceId,
        string displayName,
        IAdapter adapter,
        Action<IDevice>? releaseNative = null,
        IDevice? discoveredDevice = null,
        Func<CancellationToken, Task>? waitForScan = null,
        bool? isApple = null,
        TimeSpan? scanWaitTimeout = null,
        TimeSpan? connectTimeout = null,
        TimeSpan? gattTimeout = null,
        TimeSpan? startUpdatesTimeout = null,
        TimeSpan? mtuTimeout = null)
    {
        this.deviceId = deviceId;
        this.displayName = displayName;
        _adapter = adapter;
        _releaseNative = releaseNative ?? ReleaseNative;
        _discoveredDevice = discoveredDevice;
        _waitForScan = waitForScan ?? BleScanner.WaitForScanAsync;
        _isApple = isApple ?? (OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst());
        _scanWaitTimeout = scanWaitTimeout ?? DefaultScanWaitTimeout;
        _connectTimeout = connectTimeout ?? DefaultConnectTimeout;
        _gattTimeout = gattTimeout ?? DefaultGattTimeout;
        _startUpdatesTimeout = startUpdatesTimeout ?? DefaultStartUpdatesTimeout;
        _mtuTimeout = mtuTimeout ?? DefaultMtuTimeout;
    }

    private IDevice? _device;
    private ICharacteristic? _rx;
    private ICharacteristic? _tx;
    private int _mtuPayload = 20; // conservative default until MTU is negotiated

    private readonly Channel<byte[]> _incoming =
        Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private byte[] _pending = Array.Empty<byte>();
    private int _pendingOffset;

    public TransportKind Kind => TransportKind.Ble;
    public string DisplayName => displayName;
    public bool IsConnected => _device?.State == DeviceState.Connected;
    internal int MtuPayload => _mtuPayload;

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        // StopWatching cancels the window, but native scan cleanup is asynchronous. Bound the wait
        // so a StopScanning callback that never arrives cannot block connecting forever.
        using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            waiting.CancelAfter(_scanWaitTimeout);
            try { await _waitForScan(waiting.Token).WaitAsync(waiting.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Console.WriteLine("[BLE] Timed out waiting for scan cleanup; connecting anyway.");
            }
        }
        // A cached GATT may still look connected after Android suspended the activity.
        // Close only this device's old session before opening a fresh one.
        foreach (var stale in _adapter.ConnectedDevices ?? Array.Empty<IDevice>())
            if (stale.Id == deviceId) await CloseDeviceAsync(stale);

        // Android's default transport may pick BR/EDR for a device it has not cached as LE.
        var parameters = new ConnectParameters(autoConnect: false, forceBleTransport: true);
        await RunStepAsync("CONNECT", _connectTimeout, ct, async step =>
        {
            if (_discoveredDevice is { } known)
            {
                // Kept before awaiting, so DisposeAsync closes a connect attempt that timed out.
                _device = known;
                await _adapter.ConnectToDeviceAsync(known, parameters, step).WaitAsync(step);
            }
            else
            {
                _device = await _adapter.ConnectToKnownDeviceAsync(deviceId, parameters, step).WaitAsync(step);
            }
        });

        // Android starts on a slow, power-saving interval; commands are request/response round trips.
        try { _device!.UpdateConnectionInterval(ConnectionInterval.High); }
        catch { /* not supported on this platform */ }

        var service = await RunStepAsync("SERVICE", _gattTimeout, ct,
                step => _device!.GetServiceAsync(NordicUart.Service, step).WaitAsync(step))
            ?? throw new InvalidOperationException(Strings.Ble_NoUart);
        _rx = await RunStepAsync("RX", _gattTimeout, ct,
                step => service.GetCharacteristicAsync(NordicUart.Rx, step).WaitAsync(step))
            ?? throw new InvalidOperationException(Strings.Ble_NoRx);
        _tx = await RunStepAsync("TX", _gattTimeout, ct,
                step => service.GetCharacteristicAsync(NordicUart.Tx, step).WaitAsync(step))
            ?? throw new InvalidOperationException(Strings.Ble_NoTx);

        // Acknowledged writes: a write command the device rejects (e.g. BLE pairing is enabled and
        // the link is not encrypted yet) is dropped silently, and the reply then never comes. A
        // request surfaces the error, and Android starts pairing on it.
        _rx.WriteType = CharacteristicWriteType.WithResponse;

        _tx.ValueUpdated += OnTxValueUpdated;
        await RunStepAsync("NOTIFY", _startUpdatesTimeout, ct,
            step => _tx.StartUpdatesAsync(step).WaitAsync(step));

        // MTU only after GATT discovery and the CCCD write: the firmware starts its own ATT MTU
        // exchange on connect and Android 14+ negotiates 517 by itself, so a request right after
        // connecting can collide with it and onMtuChanged never arrives.
        await UpdateMtuPayloadAsync(ct);

        _adapter.DeviceDisconnected += OnDeviceDisconnected;
        _adapter.DeviceConnectionLost += OnDeviceConnectionLost;
    }

    private static async Task RunStepAsync(string step, TimeSpan timeout, CancellationToken ct, Func<CancellationToken, Task> action) =>
        await RunStepAsync<bool>(step, timeout, ct, async token => { await action(token); return true; });

    private static async Task<T> RunStepAsync<T>(string step, TimeSpan timeout, CancellationToken ct, Func<CancellationToken, Task<T>> action)
    {
        using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stepCts.CancelAfter(timeout);
        try
        {
            return await action(stepCts.Token);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            Console.WriteLine($"[BLE] Step {step} timed out after {timeout.TotalSeconds:0.#} s.");
            // The stage code stays readable in a screenshot of the localized message.
            throw new TimeoutException($"{Strings.Ble_ConnectTimeout} [BLE/{step}]", ex);
        }
    }

    private async Task UpdateMtuPayloadAsync(CancellationToken ct)
    {
        using var mtuCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        mtuCts.CancelAfter(_mtuTimeout);
        try
        {
            var mtu = await _device!.RequestMtuAsync(MaxRequestedMtu, mtuCts.Token).WaitAsync(mtuCts.Token);
            // Plugin.BLE on Apple platforms returns GetMaximumWriteValueLength(WithoutResponse),
            // which already excludes the 3-byte ATT header.
            var payload = Math.Min(_isApple ? mtu : mtu - 3, MaxMtuPayload);
            if (payload >= 20) _mtuPayload = payload;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Console.WriteLine("[BLE] MTU negotiation timed out; keeping the 20-byte payload.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"[BLE] MTU negotiation failed; keeping the 20-byte payload: {ex.GetType().Name}");
        }
    }

    private void OnTxValueUpdated(object? sender, CharacteristicUpdatedEventArgs e)
    {
        var value = e.Characteristic.Value;
        if (value is { Length: > 0 })
            _incoming.Writer.TryWrite(value);
    }

    private void OnDeviceDisconnected(object? sender, DeviceEventArgs e) => HandleDrop(e.Device);
    private void OnDeviceConnectionLost(object? sender, DeviceErrorEventArgs e) => HandleDrop(e.Device);

    private void HandleDrop(IDevice? device)
    {
        if (ReferenceEquals(device, _device))
            _incoming.Writer.TryComplete();
    }

    public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        if (_rx is null) throw new InvalidOperationException(Strings.Tcp_NotConnected);
        var offset = 0;
        while (offset < data.Length)
        {
            var len = Math.Min(_mtuPayload, data.Length - offset);
            var chunk = data.Slice(offset, len).ToArray();
            var status = await _rx.WriteAsync(chunk, ct).WaitAsync(ct);
            if (status != 0)
            {
                var error = new IOException($"Bluetooth write failed ({status})");
                _incoming.Writer.TryComplete(error);
                throw error;
            }
            offset += len;
        }
    }

    public async Task<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        // Serve any leftover from a previous oversized notification first.
        if (_pendingOffset < _pending.Length)
            return DrainPending(buffer);

        byte[] chunk;
        try
        {
            chunk = await _incoming.Reader.ReadAsync(ct);
        }
        catch (ChannelClosedException)
        {
            throw new InvalidOperationException(Strings.Ble_LinkClosed);
        }

        _pending = chunk;
        _pendingOffset = 0;
        return DrainPending(buffer);
    }

    private int DrainPending(Memory<byte> buffer)
    {
        var n = Math.Min(buffer.Length, _pending.Length - _pendingOffset);
        _pending.AsSpan(_pendingOffset, n).CopyTo(buffer.Span);
        _pendingOffset += n;
        return n;
    }

    public async ValueTask DisposeAsync()
    {
        _adapter.DeviceDisconnected -= OnDeviceDisconnected;
        _adapter.DeviceConnectionLost -= OnDeviceConnectionLost;
        _incoming.Writer.TryComplete();
        if (_tx is not null)
        {
            _tx.ValueUpdated -= OnTxValueUpdated;
            // Closing the link stops notifications too. A separate CCCD write can wait
            // behind a stalled GATT operation and prevent Disconnect from ever starting.
        }
        var device = _device;
        _tx = _rx = null;
        _device = null;
        if (device is not null) await CloseDeviceAsync(device);
    }

    private async Task CloseDeviceAsync(IDevice device)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await _adapter.DisconnectDeviceAsync(device, timeout.Token).WaitAsync(timeout.Token); }
        catch { /* the native disconnect callback may never arrive */ }
        finally { _releaseNative(device); }
    }

    private void ReleaseNative(IDevice device)
    {
#if ANDROID
        // Plugin.BLE normally closes GATT from its disconnect callback. A missing callback
        // must not leave an Android connection behind after our two-second timeout.
        if (device is global::Plugin.BLE.Android.Device native)
        {
            try { native.CloseGatt(); } catch { /* Bluetooth may already be off */ }
            if (_adapter is global::Plugin.BLE.Android.Adapter adapter)
            {
                foreach (var entry in adapter.ConnectedDeviceRegistry)
                    if (ReferenceEquals(entry.Value, device))
                        adapter.ConnectedDeviceRegistry.TryRemove(entry);
                adapter.HandleDisconnectedDevice(false, device);
            }
        }
#endif
    }
}

/// <summary>
/// Scans for nearby Chameleon devices advertising a name beginning with "Chameleon".
/// The Nordic UART service alone does not identify a Chameleon: unrelated devices use it too.
/// </summary>
public sealed class BleScanner : ITransportScanner, ITransportWatcher
{
    private readonly IAdapter _adapter;
    private readonly IBluetoothLE _ble;

    public BleScanner() : this(CrossBluetoothLE.Current) { }

    internal BleScanner(IBluetoothLE ble)
    {
        _ble = ble;
        _adapter = ble.Adapter;
    }

    public TransportKind Kind => TransportKind.Ble;
    public string DisplayName => "Bluetooth LE";

    // The adapter scans for one caller at a time: a second StartScanning returns at once and its
    // StopScanning would cut the first one short, so overlapping callers share the running scan.
    private static readonly object Gate = new();
    private static Task<IReadOnlyList<TransportCandidate>>? _running;
    private static readonly Stopwatch ScanClock = Stopwatch.StartNew();
    private static TimeSpan _nextScan;
    // Also covers short/cancelled windows and repeated Rescan taps: stay below Android's
    // five scan starts per 30 seconds even when the page is repeatedly reopened.
    private static readonly TimeSpan MinimumScanInterval = TimeSpan.FromSeconds(7);

    internal static async Task WaitForScanAsync(CancellationToken ct)
    {
        Task? running;
        lock (Gate) running = _running;
        if (running is null) return;
        try { await running.WaitAsync(ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { /* a failed scan must not block connection */ }
    }

    /// <summary>Scan window for an explicit Rescan.</summary>
    private static readonly TimeSpan RescanWindow = TimeSpan.FromSeconds(6);

    // Watching scans in back-to-back windows. Android silently blocks an app that starts more than
    // five scans in 30 s, so windows are long, with a short pause between them.
    private static readonly TimeSpan WatchWindow = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan WatchPause = TimeSpan.FromSeconds(1);

    // A watched device stays listed while it was seen in the current or the previous window, so it
    // drops out about one window after it goes to sleep or out of range.
    private readonly object _watchGate = new();
    // Native handles from scanning, so connecting does not have to look the device up again by ID.
    private readonly ConcurrentDictionary<Guid, IDevice> _discovered = new();
    private CancellationTokenSource? _watch;
    private Action<IReadOnlyList<TransportCandidate>>? _changed;
    private Dictionary<Guid, TransportCandidate> _lastWindow = new();
    private Dictionary<Guid, TransportCandidate> _thisWindow = new();

    public Task<IReadOnlyList<TransportCandidate>> ScanAsync(CancellationToken ct = default) =>
        ScanAsync(RescanWindow, ct);

    private Task<IReadOnlyList<TransportCandidate>> ScanAsync(TimeSpan window, CancellationToken ct)
    {
        lock (Gate)
        {
            var running = _running is { IsCompleted: false } ? _running : _running = ScanCoreAsync(window, ct);
            return running.WaitAsync(ct);
        }
    }

    public void StartWatching(Action<IReadOnlyList<TransportCandidate>> changed)
    {
        lock (_watchGate)
        {
            _changed = changed;
            if (_watch is not null) return;
            _watch = new CancellationTokenSource();
            _ = WatchLoopAsync(_watch.Token);
        }
    }

    public void StopWatching()
    {
        lock (_watchGate)
        {
            // Not disposed: the running window may still be linking to its token.
            _watch?.Cancel();
            _watch = null;
            _changed = null;
            _lastWindow = new();
            _thisWindow = new();
        }
    }

    private async Task WatchLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var found = await ScanAsync(WatchWindow, ct);
                    foreach (var candidate in found) Seen(candidate, Guid.Parse(candidate.Id));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    // Permission may still be pending on first launch; Bluetooth may be toggled
                    // during a window. Keep watching so granting/enabling it recovers automatically.
                    Console.WriteLine($"[BLE] Scan failed, retrying: {ex.GetType().Name}");
                    await Task.Delay(WatchPause, ct);
                    continue;
                }
                lock (_watchGate)
                {
                    if (ct.IsCancellationRequested) return;
                    _lastWindow = _thisWindow;
                    _thisWindow = new();
                }
                Report();
                await Task.Delay(WatchPause, ct);
            }
        }
        catch (OperationCanceledException) { /* stopped */ }
        catch (Exception ex) { Console.WriteLine($"[BLE] Watch failed: {ex.GetType().Name}"); }
    }

    private void Seen(TransportCandidate candidate, Guid id)
    {
        bool isNew;
        lock (_watchGate)
        {
            if (_watch is null) return;
            isNew = !_lastWindow.ContainsKey(id) && !_thisWindow.ContainsKey(id);
            _thisWindow[id] = candidate;
        }
        if (isNew) Report();
    }

    private void Report()
    {
        Action<IReadOnlyList<TransportCandidate>>? changed;
        List<TransportCandidate> list;
        lock (_watchGate)
        {
            changed = _changed;
            if (changed is null) return;
            var merged = new Dictionary<Guid, TransportCandidate>(_lastWindow);
            foreach (var (id, c) in _thisWindow) merged[id] = c;
            list = merged.Values.OrderBy(c => c.DisplayName).ThenBy(c => c.Id).ToList();
        }
        changed(list);
    }

    private async Task<IReadOnlyList<TransportCandidate>> ScanCoreAsync(TimeSpan window, CancellationToken ct)
    {
        var found = new ConcurrentDictionary<Guid, TransportCandidate>();
#if ANDROID
        // MainActivity requests permissions asynchronously. Do not start the plugin's native
        // scanner until the result arrives (a native startup exception can leave it marked busy).
        var permission = OperatingSystem.IsAndroidVersionAtLeast(31)
            ? global::Android.Manifest.Permission.BluetoothScan
            : global::Android.Manifest.Permission.AccessFineLocation;
        if (global::Android.App.Application.Context.CheckSelfPermission(permission) != global::Android.Content.PM.Permission.Granted ||
            OperatingSystem.IsAndroidVersionAtLeast(31) &&
            global::Android.App.Application.Context.CheckSelfPermission(global::Android.Manifest.Permission.BluetoothConnect) != global::Android.Content.PM.Permission.Granted)
            throw new InvalidOperationException(Strings.Ble_NoPermission);
#endif
        if (!_ble.IsAvailable || !_ble.IsOn)
            return Array.Empty<TransportCandidate>();

        // Connected peripherals need not advertise. Android reports a system-connected
        // device as Limited when this app has no usable GATT; paired-but-offline devices
        // are Disconnected and must not be presented as present.
        foreach (var d in (_adapter.ConnectedDevices ?? Array.Empty<IDevice>())
                     .Concat(_adapter.GetSystemConnectedOrPairedDevices() ?? Array.Empty<IDevice>()))
        {
            if (d.State is not (DeviceState.Connected or DeviceState.Limited) || !IsChameleon(d)) continue;
            _discovered[d.Id] = d;
            var candidate = Candidate(d, "Bluetooth LE");
            found[d.Id] = candidate;
            Seen(candidate, d.Id);
        }

        // ScanCore is shared process-wide. A cancelled watch can still be cleaning up when
        // a new watch starts; rate limiting and native cleanup must finish before the next start.
        var delay = _nextScan - ScanClock.Elapsed;
        if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
        ct.ThrowIfCancellationRequested();

        void OnDiscovered(object? sender, DeviceEventArgs e)
        {
            var d = e.Device;
            if (d is null || !IsChameleon(d)) return;
            _discovered[d.Id] = d;
            var candidate = Candidate(d, $"BLE · RSSI {d.Rssi}");
            found[d.Id] = candidate;
            Seen(candidate, d.Id);
        }

        // Re-evaluate every packet: a first advertisement may lack the Chameleon name
        // carried in a later scan response. Also refresh sightings throughout the window.
        _adapter.DeviceAdvertised += OnDiscovered;
        try
        {
            using var scanCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            scanCts.CancelAfter(window);
            _adapter.ScanMode = ScanMode.LowLatency;
            _nextScan = ScanClock.Elapsed + MinimumScanInterval;
            await _adapter.StartScanningForDevicesAsync(
                new ScanFilterOptions(),
                allowDuplicatesKey: true,
                cancellationToken: scanCts.Token);
        }
        catch (OperationCanceledException) { /* scan window elapsed */ }
        finally
        {
            try { await _adapter.StopScanningForDevicesAsync().WaitAsync(TimeSpan.FromSeconds(3)); } catch { /* ignore */ }
            _adapter.DeviceAdvertised -= OnDiscovered;
        }

        return new List<TransportCandidate>(found.Values);
    }

    public ITransport Create(TransportCandidate candidate)
    {
        var id = Guid.Parse(candidate.Id);
        _discovered.TryGetValue(id, out var device);
        return new BleTransport(id, candidate.DisplayName, _adapter, discoveredDevice: device);
    }

    private static TransportCandidate Candidate(IDevice d, string detail) => new(
        TransportKind.Ble, d.Id.ToString(),
        d.Name!, detail);

    private static bool IsChameleon(IDevice d) =>
        d.Name?.StartsWith("Chameleon", StringComparison.OrdinalIgnoreCase) == true;
}
