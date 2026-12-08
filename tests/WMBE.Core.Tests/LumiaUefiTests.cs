using System.IO;
using System.Linq;
using System.Text;
using Wmbe.Core.Devices;
using Wmbe.Core.Engines;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

/// <summary>
/// The read-only Lumia UEFI protocol: parsing (against the real reply a Lumia 950 gave on 2026-12-07),
/// the command allow-list, and the engine's interrupt-boot / product-read / continue flows against a
/// simulated phone.
/// </summary>
public class LumiaUefiTests
{
    private static byte[] RealFlashAppReply() =>
        Convert.FromHexString(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "uefi", "talkman-flashapp-nokv.hex")).Trim());

    // ------------------------------------------------------------------ parsing

    [Fact]
    public void Real_950_flash_app_reply_parses()
    {
        var info = LumiaUefiProtocol.ParseInfo(RealFlashAppReply());

        Assert.True(info.Ok);
        Assert.Equal(LumiaUefiApp.FlashApp, info.App);
        Assert.Equal((2, 41, 2, 75), (info.ProtocolMajor, info.ProtocolMinor, info.AppMajor, info.AppMinor));
        Assert.Equal("Microsoft.MSM8992.P6218.1.0", info.PlatformId);
        Assert.Equal("MSM8992", info.Soc);
        Assert.Equal(LumiaModelId.Lumia950, info.Model!.Id);
        Assert.Equal(61071360u, info.EmmcSectors);
        Assert.Equal(2363392u, info.TransferSize);
        Assert.Equal(2359296u, info.WriteBufferSize);
        Assert.True(info.AsyncSupport);
        Assert.True(info.MmosOverUsb);

        var s = info.Security!;
        Assert.True(s.PlatformSecureBoot);
        Assert.True(s.SecureFfu);
        Assert.False(s.RdcPresent);
        Assert.False(s.Authenticated);
        Assert.True(s.BootloaderSecure); // matches WPinternals after the thor2 recovery: locked
        Assert.Contains("locked", info.BootloaderText);
        Assert.Equal((ushort)0x000F, info.SecureFfuProtocolMask); // SyncV1|AsyncV1|SyncV2|AsyncV2
        Assert.True(info.SupportsSecureFlashV2);
        Assert.Empty(info.OtherSubblocks);
    }

    [Fact]
    public void Unlocked_phone_reports_security_disabled()
    {
        var r = RealFlashAppReply();
        // The security subblock: ID 0x0F, length 9, payload [version, psb, sffu, jtag, rdc, auth, uefi, shk, …].
        int at = FindSubblock(r, 0x0F);
        r[at + 3 + 5] = 1; // authenticated
        Assert.False(LumiaUefiProtocol.ParseInfo(r).Security!.BootloaderSecure);
    }

    [Fact]
    public void Boot_manager_reply_decodes_only_its_own_subblocks()
    {
        // NOKV, pad, app 1, protocol 2.0, app 1.5, two subblocks: 0x01 transfer size, 0x04 flash-app version.
        var r = Bytes("NOKV", 0x00, 0x01, 0x02, 0x00, 0x01, 0x05, 0x02,
                      0x01, 0x00, 0x04, 0x00, 0x01, 0x00, 0x00,
                      0x04, 0x00, 0x04, 0x02, 0x29, 0x02, 0x4B);
        var info = LumiaUefiProtocol.ParseInfo(r);

        Assert.Equal(LumiaUefiApp.BootManager, info.App);
        Assert.Equal(65536u, info.TransferSize);
        Assert.Equal("protocol 2.41, app 2.75", info.FlashAppVersion);
        Assert.Null(info.SdCardSectors);  // 0x04 means something else in the flash app
        Assert.Null(info.Security);
        Assert.Equal("not reported in this mode", info.BootloaderText);
    }

    [Theory]
    [InlineData(null, "didn't answer")]
    [InlineData("NOKU", "doesn't support")]
    [InlineData("NOKV\0\u0002", "too short")]
    [InlineData("HELLO", "Unexpected")]
    public void Bad_info_replies_fail_cleanly(string? reply, string expected)
    {
        var info = LumiaUefiProtocol.ParseInfo(reply is null ? null : Encoding.ASCII.GetBytes(reply));
        Assert.False(info.Ok);
        Assert.Contains(expected, info.Error);
    }

    [Fact]
    public void Truncated_subblock_keeps_the_header()
    {
        var r = RealFlashAppReply()[..40];
        var info = LumiaUefiProtocol.ParseInfo(r);
        Assert.True(info.Ok);
        Assert.Equal(LumiaUefiApp.FlashApp, info.App);
        Assert.Null(info.PlatformId);
    }

    [Fact]
    public void Read_param_and_phone_info_replies()
    {
        var p = new byte[0x11 + 5];
        Encoding.ASCII.GetBytes("NOKXFR").CopyTo(p, 0);
        p[0x10] = 5;
        Encoding.ASCII.GetBytes("1.2.3").CopyTo(p, 0x11);
        Assert.Equal("1.2.3", Encoding.ASCII.GetString(LumiaUefiProtocol.ParseReadParam(p)!));
        Assert.Null(LumiaUefiProtocol.ParseReadParam(new byte[5]));

        Assert.Equal("RM-1104", LumiaUefiProtocol.ParsePhoneInfoValue(PhoneInfoReply("RM-1104")));
        Assert.Null(LumiaUefiProtocol.ParsePhoneInfoValue(Encoding.ASCII.GetBytes("NOKU")));

        var text = "TYPE: RM-1104\nCTR: 059X4S9\nIMEI: 000";
        var legacy = new byte[8 + text.Length];
        Encoding.ASCII.GetBytes("NOKH").CopyTo(legacy, 0);
        legacy[4] = 0; legacy[5] = (byte)text.Length;
        Encoding.ASCII.GetBytes(text).CopyTo(legacy, 8);
        var map = LumiaUefiProtocol.ParseLegacyPhoneInfo(legacy);
        Assert.Equal("RM-1104", map["TYPE"]);
        Assert.Equal("059X4S9", map["CTR"]);
    }

    [Fact]
    public void Switch_replies()
    {
        Assert.True(LumiaUefiProtocol.ParseSwitchReply(null).Ok);
        Assert.True(LumiaUefiProtocol.ParseSwitchReply(Bytes("NOKXCB", 0, 0)).Ok);
        Assert.False(LumiaUefiProtocol.ParseSwitchReply(Bytes("NOKXCB", 0, 5)).Ok);
        Assert.False(LumiaUefiProtocol.ParseSwitchReply(Encoding.ASCII.GetBytes("NOKU")).Ok);
    }

    // ------------------------------------------------------------------ allow-list

    [Fact]
    public void Builders_produce_exact_requests()
    {
        Assert.Equal("NOKV", Encoding.ASCII.GetString(LumiaUefiProtocol.InfoRequest()));
        Assert.Equal(Bytes("NOKXFR", 0, 'F', 'V', 'E', 'R'), LumiaUefiProtocol.ReadParamRequest("FVER"));
        var ph = LumiaUefiProtocol.PhoneInfoRequest("CTR");
        Assert.Equal(16, ph.Length);
        Assert.Equal("NOKXPHCTR", Encoding.ASCII.GetString(ph).TrimEnd('\0'));
        Assert.Equal("NOKXCBF", Encoding.ASCII.GetString(LumiaUefiProtocol.SwitchRequest(LumiaUefiProtocol.SwitchToFlashApp)));

        Assert.Throws<ArgumentException>(() => LumiaUefiProtocol.ReadParamRequest("SS"));
        Assert.Throws<ArgumentException>(() => LumiaUefiProtocol.PhoneInfoRequest("IMEI"));
        Assert.Throws<ArgumentException>(() => LumiaUefiProtocol.SwitchRequest("NOKXCBE"));
    }

    [Fact]
    public void Allow_list_admits_only_read_only_queries_and_mode_switches()
    {
        foreach (var ok in new[]
        {
            LumiaUefiProtocol.InfoRequest(), LumiaUefiProtocol.ReadParamRequest("FVER"),
            LumiaUefiProtocol.PhoneInfoRequest("TYPE"), LumiaUefiProtocol.PhoneInfoRequest("CTR"),
            LumiaUefiProtocol.LegacyPhoneInfoRequest(), LumiaUefiProtocol.ContinueBootRequest(),
            LumiaUefiProtocol.SwitchRequest(LumiaUefiProtocol.SwitchToFlashApp),
            LumiaUefiProtocol.SwitchRequest(LumiaUefiProtocol.SwitchToPhoneInfoApp),
            LumiaUefiProtocol.SwitchRequest(LumiaUefiProtocol.SwitchToWindows),
        })
            Assert.True(LumiaUefiProtocol.IsAllowed(ok), Encoding.ASCII.GetString(ok));

        // Flash, write-param, relock, unlock, emergency mode, mass storage, reboot, boot-manager provisioning.
        foreach (var bad in new[] { "NOKF", "NOKXFW", "NOKXFO", "NOKXFI", "NOKXFF", "NOKXFS", "NOKXCBE", "NOKXCBM",
                                    "NOKXCBR", "NOKXCBZ", "NOKM", "NOKR", "NOKZ", "NOKS", "NOKXBW", "NOKXBH", "NOKXCP", "NOKAX" })
            Assert.False(LumiaUefiProtocol.IsAllowed(Encoding.ASCII.GetBytes(bad)), bad);

        var writeParam = LumiaUefiProtocol.ReadParamRequest("FVER");
        Encoding.ASCII.GetBytes("BOCL").CopyTo(writeParam, 7);
        Assert.False(LumiaUefiProtocol.IsAllowed(writeParam));
        Assert.False(LumiaUefiProtocol.IsAllowed(Bytes("NOKXPHIMEI", 0, 0, 0, 0, 0, 0)));
        Assert.False(LumiaUefiProtocol.IsAllowed(null));
    }

    // ------------------------------------------------------------------ engine against a simulated phone

    [Fact]
    public async Task Interrupt_boot_catches_the_boot_manager_and_confirms_flash_mode()
    {
        var phone = new SimPhone { App = LumiaUefiApp.BootManager, PresentAfterPolls = 3 };
        var engine = phone.Engine();

        var result = await engine.InterruptBootAsync(TimeSpan.FromSeconds(5));

        Assert.True(result.Ok, result.Message);
        Assert.Equal(LumiaUefiApp.FlashApp, result.Info!.App);
        Assert.Contains("NOKXCBF", phone.Sent);
        Assert.All(phone.RawSent, r => Assert.True(LumiaUefiProtocol.IsAllowed(r)));
    }

    [Fact]
    public async Task Interrupt_boot_reports_failure_when_the_phone_does_not_answer_from_flash()
    {
        var phone = new SimPhone { App = LumiaUefiApp.BootManager, IgnoreSwitches = true };
        var engine = phone.Engine();
        engine.SwitchSettle = TimeSpan.FromMilliseconds(200);

        var result = await engine.InterruptBootAsync(TimeSpan.FromSeconds(2));

        Assert.False(result.Ok);
        Assert.Contains("didn't answer from flash mode", result.Message);
    }

    [Fact]
    public async Task Interrupt_boot_with_phone_already_in_flash_sends_no_switch()
    {
        var phone = new SimPhone { App = LumiaUefiApp.FlashApp };
        var result = await phone.Engine().InterruptBootAsync(TimeSpan.FromSeconds(2));
        Assert.True(result.Ok);
        Assert.DoesNotContain(phone.Sent, s => s.StartsWith("NOKXCB"));
    }

    [Fact]
    public async Task Interrupt_boot_times_out_without_a_phone()
    {
        var phone = new SimPhone { PresentAfterPolls = int.MaxValue };
        var result = await phone.Engine().InterruptBootAsync(TimeSpan.FromMilliseconds(150));
        Assert.False(result.Ok);
        Assert.Contains("didn't appear", result.Message);
        Assert.Empty(phone.Sent);
    }

    [Theory]
    [InlineData("thor2")]
    [InlineData("WPinternals")]
    [InlineData("WindowsDeviceRecoveryTool")]
    public async Task Nothing_is_sent_while_another_tool_runs(string process)
    {
        var phone = new SimPhone { App = LumiaUefiApp.BootManager, Processes = { process } };
        var engine = phone.Engine();

        Assert.False((await engine.InterruptBootAsync(TimeSpan.FromSeconds(1))).Ok);
        Assert.False((await engine.ReadInfoAsync()).Ok);
        Assert.Null(await engine.ReadInfoAsync(skipIfBusy: true));
        Assert.False((await engine.ReadProductAsync()).Ok);
        Assert.False((await engine.ContinueToWindowsAsync()).Ok);
        Assert.Empty(phone.Sent);
        Assert.Equal(0, phone.Opens);
    }

    [Fact]
    public async Task Nothing_is_sent_while_suspended_for_a_recovery_run()
    {
        var phone = new SimPhone { App = LumiaUefiApp.FlashApp };
        var engine = phone.Engine();
        engine.Suspended = true;

        Assert.Null(await engine.ReadInfoAsync(skipIfBusy: true));
        Assert.Contains("recovery run", (await engine.InterruptBootAsync(TimeSpan.FromSeconds(1))).Message);
        Assert.Empty(phone.Sent);
    }

    [Fact]
    public async Task Read_info_in_flash_mode_reads_the_firmware_version()
    {
        var phone = new SimPhone { App = LumiaUefiApp.FlashApp };
        var info = await phone.Engine().ReadInfoAsync();
        Assert.True(info!.Ok);
        Assert.Equal("01078.00017.15452.59000", info.FirmwareVersion);
        Assert.Equal(new[] { "NOKV", "NOKXFR" }, phone.Sent);
    }

    [Fact]
    public async Task Read_product_round_trips_through_the_phone_info_app()
    {
        var phone = new SimPhone { App = LumiaUefiApp.FlashApp };
        var readout = await phone.Engine().ReadProductAsync();

        Assert.True(readout.Ok, readout.Error);
        Assert.Equal("RM-1104", readout.ProductType);
        Assert.Equal("059X4S9", readout.ProductCode);
        Assert.Equal(LumiaModelId.Lumia950, readout.Model!.Id);
        Assert.Null(readout.Note);
        Assert.Equal(LumiaUefiApp.FlashApp, phone.App); // back in flash mode
        Assert.Contains("NOKXCBP", phone.Sent);
        Assert.Equal("NOKXCBF", phone.Sent.Last(s => s.StartsWith("NOKXCB")));
        Assert.DoesNotContain(phone.Sent, s => s.Contains("IMEI"));
        Assert.All(phone.RawSent, r => Assert.True(LumiaUefiProtocol.IsAllowed(r)));
    }

    [Fact]
    public async Task Read_product_refuses_in_the_boot_manager()
    {
        var phone = new SimPhone { App = LumiaUefiApp.BootManager };
        var readout = await phone.Engine().ReadProductAsync();
        Assert.False(readout.Ok);
        Assert.Contains("Interrupt boot", readout.Error);
        Assert.DoesNotContain(phone.Sent, s => s.StartsWith("NOKXCB"));
    }

    [Fact]
    public async Task Continue_to_windows_from_flash_waits_for_the_phone_to_leave()
    {
        var phone = new SimPhone { App = LumiaUefiApp.FlashApp };
        var result = await phone.Engine().ContinueToWindowsAsync();
        Assert.True(result.Ok, result.Message);
        Assert.Contains("NOKXCBW", phone.Sent);
    }

    [Fact]
    public async Task Continue_from_boot_manager_uses_continue_boot()
    {
        var phone = new SimPhone { App = LumiaUefiApp.BootManager };
        var result = await phone.Engine().ContinueToWindowsAsync();
        Assert.True(result.Ok, result.Message);
        Assert.Contains("NOKA", phone.Sent);
    }

    // ------------------------------------------------------------------ applying answers to a detected phone

    [Fact]
    public void Flash_phone_gets_its_model_from_the_platform_id()
    {
        var phone = new ConnectedPhone { Mode = LumiaConnectionMode.Flash, InstanceId = "USB\\X" };
        LumiaPhoneIdentity.ApplyUefi(phone, LumiaUefiProtocol.ParseInfo(RealFlashAppReply()), null);
        LumiaPhoneIdentity.ApplyLastSeen(new[] { phone }, "RM-1085"); // a different last-seen phone must not override

        Assert.Equal(LumiaModelId.Lumia950, phone.Model!.Id);
        Assert.Equal(PhoneModelSource.PlatformId, phone.ModelSource);
        Assert.True(phone.ModelConfirmed);
        Assert.Null(phone.RmCode);
        Assert.Equal("", phone.VariantText);
        Assert.Equal("Flash mode", phone.ModeText);
        Assert.Contains("MSM8992", phone.ModelSourceText);
    }

    [Fact]
    public void Product_readout_adds_the_rm_code_and_product_code()
    {
        var phone = new ConnectedPhone { Mode = LumiaConnectionMode.Flash };
        var product = new LumiaProductReadout { Ok = true, ProductType = "RM-1118", ProductCode = "059X4S9",
                                                Model = LumiaModelCatalog.ByProductCode("RM-1118") };
        LumiaPhoneIdentity.ApplyUefi(phone, LumiaUefiProtocol.ParseInfo(RealFlashAppReply()), product);

        Assert.Equal("RM-1118", phone.RmCode);
        Assert.Equal("059X4S9", phone.ProductCode);
        Assert.True(phone.DualSim);
        Assert.Equal(PhoneModelSource.PhoneInfoApp, phone.ModelSource);
        Assert.Equal("Lumia 950 · RM-1118", phone.Headline);
    }

    [Fact]
    public void Product_readout_that_contradicts_the_chipset_is_ignored()
    {
        var phone = new ConnectedPhone { Mode = LumiaConnectionMode.Flash };
        var xl = new LumiaProductReadout { Ok = true, ProductType = "RM-1085", Model = LumiaModelCatalog.ByProductCode("RM-1085") };
        LumiaPhoneIdentity.ApplyUefi(phone, LumiaUefiProtocol.ParseInfo(RealFlashAppReply()), xl);
        Assert.Equal(LumiaModelId.Lumia950, phone.Model!.Id);
        Assert.Null(phone.RmCode);
    }

    [Fact]
    public void Boot_manager_shows_as_starting_up_without_a_model()
    {
        var phone = new ConnectedPhone { Mode = LumiaConnectionMode.Flash };
        LumiaPhoneIdentity.ApplyUefi(phone, LumiaUefiProtocol.ParseInfo(Bytes("NOKV", 0, 1, 2, 0, 1, 0, 0)), null);
        Assert.Equal("Boot manager (starting up)", phone.ModeText);
        Assert.Null(phone.Model);
    }

    // ------------------------------------------------------------------ helpers

    private static int FindSubblock(byte[] r, byte id)
    {
        int off = 11;
        for (int i = 0; i < r[10]; i++)
        {
            if (r[off] == id) return off;
            off += 3 + ((r[off + 1] << 8) | r[off + 2]);
        }
        throw new InvalidOperationException("subblock not found");
    }

    private static byte[] Bytes(string ascii, params object[] rest)
    {
        var list = Encoding.ASCII.GetBytes(ascii).ToList();
        foreach (var o in rest) list.Add(o is char c ? (byte)c : Convert.ToByte(o));
        return list.ToArray();
    }

    private static byte[] PhoneInfoReply(string value)
    {
        var r = new byte[8 + value.Length];
        Encoding.ASCII.GetBytes("NOKXPH").CopyTo(r, 0);
        r[6] = 0; r[7] = (byte)value.Length;
        Encoding.ASCII.GetBytes(value).CopyTo(r, 8);
        return r;
    }

    /// <summary>A phone that answers like the real one, switching apps when told to.</summary>
    private sealed class SimPhone
    {
        public LumiaUefiApp App { get; set; } = LumiaUefiApp.FlashApp;
        public bool Present { get; set; } = true;
        public int PresentAfterPolls { get; set; }
        public bool IgnoreSwitches { get; set; }
        public List<string> Processes { get; } = new() { "explorer" };
        public List<string> Sent { get; } = new();
        public List<byte[]> RawSent { get; } = new();
        public int Opens { get; private set; }
        private int _polls;

        private bool IsPresent() => Present && ++_polls > PresentAfterPolls;

        public LumiaUefiEngine Engine() => new(new ActivityLog(),
            open: () => { Opens++; return IsPresent() ? (new Usb(this), "") : (null, "not present"); },
            present: IsPresent,
            runningProcesses: () => Processes)
        {
            PollInterval = TimeSpan.FromMilliseconds(1),
            SwitchSettle = TimeSpan.FromSeconds(2)
        };

        private byte[] Answer(byte[] req)
        {
            var text = Encoding.ASCII.GetString(req).TrimEnd('\0');
            var cmd = text.StartsWith("NOKXFR") ? "NOKXFR" : text.StartsWith("NOKXPH") ? text.Split('\0')[0] : text;
            Sent.Add(cmd);
            RawSent.Add(req);
            switch (cmd)
            {
                case "NOKV":
                    if (App == LumiaUefiApp.FlashApp) return RealFlashAppReply();
                    return Bytes("NOKV", 0, (byte)App, 2, 0, 1, 0, 0);
                case "NOKXFR":
                    var r = new byte[0x11 + 23];
                    r[0x10] = 23;
                    Encoding.ASCII.GetBytes("01078.00017.15452.59000").CopyTo(r, 0x11);
                    return r;
                case "NOKXPHTYPE": return PhoneInfoReply("RM-1104");
                case "NOKXPHCTR": return PhoneInfoReply("059X4S9");
                case "NOKXCBF": if (!IgnoreSwitches) App = LumiaUefiApp.FlashApp; return Bytes("NOKXCB", 0, 0);
                case "NOKXCBP": if (!IgnoreSwitches) App = LumiaUefiApp.PhoneInfoApp; return Bytes("NOKXCB", 0, 0);
                case "NOKXCBW": Present = false; return Bytes("NOKXCB", 0, 0);
                case "NOKA": Present = false; return Array.Empty<byte>();
                default: return Encoding.ASCII.GetBytes("NOKU");
            }
        }

        private sealed class Usb(SimPhone phone) : IUsbDevice
        {
            private byte[]? _pending;
            public bool IsOpen => true;
            public string Description => "sim-phone";
            public void Write(byte[] data, int timeoutMs = 10_000) => _pending = phone.Answer(data);
            public byte[] Read(int maxLength, int timeoutMs = 10_000)
            {
                var r = _pending ?? throw new UsbTransferException("timeout");
                _pending = null;
                return r;
            }
            public void Dispose() { }
        }
    }
}
