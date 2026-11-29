using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Localization;
using ChameLab.Mobile;
using Plugin.BLE.Abstractions.Contracts;
using Xunit;

namespace ChameLab.Tests;

/// <summary>Connection steps of the BLE transport against a synthetic Plugin.BLE adapter.</summary>
public class BleTransportTests
{
    private static readonly Guid NusRx = new("6E400002-B5A3-F393-E0A9-E50E24DCCA9E");
    private static readonly Guid NusTx = new("6E400003-B5A3-F393-E0A9-E50E24DCCA9E");

    [Theory]
    [InlineData(false, 247, 244)]
    [InlineData(false, 517, 244)] // Android 14+ may report 517; the Chameleon takes 244 bytes per write
    [InlineData(true, 185, 185)]  // Apple reports the payload length already
    public async Task MtuIsNegotiatedAfterNotificationsAndCapped(bool isApple, int reportedMtu, int payload)
    {
        var rig = new Rig { ReportedMtu = reportedMtu };
        await using var transport = rig.Transport(isApple: isApple);
        await transport.ConnectAsync();
        Assert.Equal(payload, transport.MtuPayload);
        Assert.Contains("ConnectToDevice", rig.Calls);
        Assert.DoesNotContain("ConnectToKnownDevice", rig.Calls);
        Assert.True(rig.Calls.IndexOf("StartUpdates") < rig.Calls.IndexOf("RequestMtu"));
    }

    [Fact]
    public async Task WithoutScannedHandleConnectsByKnownId()
    {
        var rig = new Rig();
        await using var transport = rig.Transport(discovered: false);
        await transport.ConnectAsync();
        Assert.Contains("ConnectToKnownDevice", rig.Calls);
        Assert.DoesNotContain("ConnectToDevice", rig.Calls);
    }

    [Fact]
    public async Task HangingMtuRequestKeepsDefaultPayload()
    {
        var rig = new Rig { Mtu = new TaskCompletionSource<int>().Task };
        await using var transport = rig.Transport(mtuTimeout: TimeSpan.FromMilliseconds(50));
        await transport.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(20, transport.MtuPayload);
    }

    [Fact]
    public async Task HangingScanCleanupDoesNotBlockConnect()
    {
        var rig = new Rig();
        await using var transport = rig.Transport(waitForScan: _ => new TaskCompletionSource().Task,
            scanWaitTimeout: TimeSpan.FromMilliseconds(50));
        await transport.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(244, transport.MtuPayload);
    }

    [Theory]
    [InlineData("CONNECT")]
    [InlineData("SERVICE")]
    [InlineData("RX")]
    [InlineData("TX")]
    [InlineData("NOTIFY")]
    public async Task HangingStepTimesOutWithItsStageCode(string stage)
    {
        var rig = new Rig { Hang = stage };
        var released = 0;
        var transport = rig.Transport(timeout: TimeSpan.FromMilliseconds(50), released: () => released++);
        var ex = await Assert.ThrowsAsync<TimeoutException>(() => transport.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal($"{Strings.Ble_ConnectTimeout} [BLE/{stage}]", ex.Message);
        Assert.IsAssignableFrom<OperationCanceledException>(ex.InnerException);
        // The device handle is known even when the connect itself hangs, so closing releases it.
        await transport.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, released);
    }

    [Fact]
    public async Task CallerCancellationStaysCancellation()
    {
        var rig = new Rig { Hang = "SERVICE" };
        await using var transport = rig.Transport();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.ConnectAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private sealed class Rig
    {
        public readonly List<string> Calls = new();
        public int ReportedMtu = 247;
        public Task<int>? Mtu;
        public string? Hang;
        private readonly IDevice _device;
        private readonly IAdapter _adapter;

        public Rig()
        {
            var rx = Fake<ICharacteristic>((_, _) => null);
            var tx = Fake<ICharacteristic>((name, _) => name switch
            {
                "StartUpdatesAsync" => Step("StartUpdates", "NOTIFY", Task.CompletedTask),
                _ => null,
            });
            var service = Fake<IService>((name, args) => name != "GetCharacteristicAsync" ? null
                : (Guid)args[0]! == NusRx ? Step("RxCharacteristic", "RX", Task.FromResult(rx))
                : (Guid)args[0]! == NusTx ? Step("TxCharacteristic", "TX", Task.FromResult(tx)) : null);
            var id = Guid.NewGuid();
            _device = Fake<IDevice>((name, _) => name switch
            {
                "get_Id" => id,
                "UpdateConnectionInterval" => true,
                "GetServiceAsync" => Step("GetService", "SERVICE", Task.FromResult(service)),
                "RequestMtuAsync" => Step("RequestMtu", null, Mtu ?? Task.FromResult(ReportedMtu)),
                _ => null,
            });
            _adapter = Fake<IAdapter>((name, _) => name switch
            {
                "ConnectToDeviceAsync" => Step("ConnectToDevice", "CONNECT", Task.CompletedTask),
                "ConnectToKnownDeviceAsync" => Step("ConnectToKnownDevice", "CONNECT", Task.FromResult(_device)),
                "DisconnectDeviceAsync" => Task.CompletedTask,
                _ => null,
            });
        }

        private object Step(string call, string? stage, Task result)
        {
            lock (Calls) Calls.Add(call);
            if (stage is null || stage != Hang) return result;
            // A native call that never completes and ignores cancellation, the worst case.
            var type = result.GetType();
            if (!type.IsGenericType) return new TaskCompletionSource().Task;
            var source = Activator.CreateInstance(typeof(TaskCompletionSource<>).MakeGenericType(type.GetGenericArguments()[0]))!;
            return source.GetType().GetProperty("Task")!.GetValue(source)!;
        }

        public BleTransport Transport(bool isApple = false, bool discovered = true, TimeSpan? timeout = null,
            TimeSpan? mtuTimeout = null, Func<CancellationToken, Task>? waitForScan = null,
            TimeSpan? scanWaitTimeout = null, Action? released = null) =>
            new(_device.Id, "Synthetic BLE", _adapter, _ => released?.Invoke(),
                discoveredDevice: discovered ? _device : null,
                waitForScan: waitForScan ?? (_ => Task.CompletedTask),
                isApple: isApple,
                scanWaitTimeout: scanWaitTimeout,
                connectTimeout: timeout,
                gattTimeout: timeout,
                startUpdatesTimeout: timeout,
                mtuTimeout: mtuTimeout);
    }

    private static T Fake<T>(Func<string, object?[], object?> call) where T : class
    {
        var result = DispatchProxy.Create<T, Proxy>();
        ((Proxy)(object)result).Call = call;
        return result;
    }

    public class Proxy : DispatchProxy
    {
        public Func<string, object?[], object?> Call = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Call(method!.Name, args ?? []);
    }
}
