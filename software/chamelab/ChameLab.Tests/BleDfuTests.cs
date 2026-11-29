using System;
using System.Collections.Generic;
using System.Reflection;
using ChameLab.Mobile;
using Plugin.BLE.Abstractions;
using Plugin.BLE.Abstractions.Contracts;
using Xunit;

namespace ChameLab.Tests;

public class BleDfuTests
{
    [Theory]
    [InlineData(23, 20)]
    [InlineData(185, 180)] // 182 would break the bootloader's 4-byte flash writes
    [InlineData(247, 244)]
    [InlineData(517, 244)] // Android 14+ may report 517
    public void DataSizeIsWordAlignedAndCapped(int mtu, int payload) =>
        Assert.Equal(payload, BleDfuChannel.DataSizeForMtu(mtu));

    [Theory]
    [InlineData("CU-1A2B", null, true)]
    [InlineData("", "59FE", true)]
    [InlineData("", "0F1859FE", true)] // the Secure DFU UUID is not the first entry
    [InlineData("", "0F18", false)]
    [InlineData("", null, false)]      // a record without data must not throw
    [InlineData("ChameleonUltra", "0F18", false)]
    public void RecognizesTheBootloaderAdvertisement(string name, string? uuids, bool expected)
    {
        var records = new List<AdvertisementRecord>
        {
            new(AdvertisementRecordType.UuidsComplete16Bit, uuids is null ? null! : Convert.FromHexString(uuids)),
        };
        var device = DispatchProxy.Create<IDevice, Proxy>();
        ((Proxy)(object)device).Values = new() { ["get_Name"] = name, ["get_AdvertisementRecords"] = records };
        Assert.Equal(expected, BleDfuLocator.IsBootloader(device));
    }

    public class Proxy : DispatchProxy
    {
        public Dictionary<string, object?> Values = new();
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Values.GetValueOrDefault(method!.Name);
    }
}
