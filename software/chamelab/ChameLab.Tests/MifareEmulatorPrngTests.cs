using System;
using System.Linq;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ChameLab.ViewModels;
using Xunit;

namespace ChameLab.Tests;

public partial class MifareWorkflowTests
{
    private static CardTransport EmulatorPrngTransport(bool legacy = false) => new()
    {
        Response = r => r.Command == Command.Mf1GetPrngType
            ? (Status.Success, legacy ? new byte[] { 1 } : new byte[] { 1, 1, 2, 3, 4 })
            : (Status.Success, Array.Empty<byte>()),
    };

    [Fact]
    public async Task Emulator_LoadWithoutPrngMetadataKeepsFactoryBehavior()
    {
        var transport = EmulatorPrngTransport();
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        await new ChameleonClient(connection).LoadCardToSlotAsync(CardFormats.FromHf14a(InspectionTag), 1);
        Assert.DoesNotContain(transport.Requests, r => r.Command is Command.Mf1SetPrngType or Command.Mf1GetPrngType);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Emulator_PrngConfigReadsLegacyAndExtendedReplies(bool legacy)
    {
        var transport = EmulatorPrngTransport(legacy);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var config = await new ChameleonClient(connection).GetMf1PrngConfigAsync();
        Assert.Equal(MifareClassicPrngType.Weak, config.Type);
        Assert.Equal(legacy ? (uint?)null : 0x01020304U, config.StaticNonce);
    }

    [Theory]
    [InlineData(0U)]
    [InlineData(0x11223344U)]
    public async Task Emulator_CustomNonceIsNotSilentlyIgnoredOnOldFirmware(uint nonce)
    {
        var transport = EmulatorPrngTransport(legacy: true);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        await Assert.ThrowsAsync<NotSupportedException>(() => new ChameleonClient(connection)
            .SetMf1PrngConfigAsync(MifareClassicPrngType.Static, nonce));
        Assert.DoesNotContain(transport.Requests, r => r.Command == Command.Mf1SetPrngType);
    }

    [Fact]
    public async Task Emulator_LegacyFirmwareCanStillUseItsOriginalStaticNonce()
    {
        var transport = EmulatorPrngTransport(legacy: true);
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        await new ChameleonClient(connection).SetMf1PrngConfigAsync(MifareClassicPrngType.Static, Mf1PrngConfig.DefaultStaticNonce);
        Assert.Equal(new byte[] { 0 }, Assert.Single(transport.Requests, r => r.Command == Command.Mf1SetPrngType).Data);
    }

    [Fact]
    public void Emulator_EditorValidatesTheStaticNonce()
    {
        var store = new MemoryKeyValueStore();
        var editor = new SlotEditorViewModel(new DeviceService([]), new CardLibrary(store),
            new SlotInfo { Index = 1, HfType = TagSpecificType.Mifare1024 }, () => { }, _ => { }, new DictionaryLibrary(store));
        editor.Hf.Pick(CardFormats.FromHf14a(InspectionTag));
        Assert.False(editor.ShowStaticNonce);
        editor.Prng = MifareClassicPrngType.Static;
        Assert.True(editor.ShowStaticNonce);
        Assert.Equal("01020304", editor.StaticNonce);
        editor.StaticNonce = "00 00 00 00"; // zero is a valid configured nonce
        Assert.Null(editor.StaticNonceError);
        editor.StaticNonce = "1234";
        Assert.NotNull(editor.StaticNonceError);
        editor.Prng = MifareClassicPrngType.Weak;
        Assert.Null(editor.StaticNonceError);
    }

    private static readonly Hf14aTag InspectionTag = new([1, 2, 3, 4], [0x44, 0], 0x08, []);
}
