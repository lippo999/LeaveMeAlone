using System.Net;
using System.Runtime.InteropServices;
using LeaveMeAlone.Services.Unblock;
using Xunit;

namespace LeaveMeAlone.Tests.Unblock;

public class DnsResolverTests
{
    private const string Domain = "www.exness.com";
    private const string RealIp = "188.164.248.11";

    [Fact]
    public async Task Combined_merges_answers_so_a_forged_one_is_not_hidden_by_a_good_one()
    {
        var servers = new FakeResolver().Answer(Domain, RealIp);
        var windows = new FakeResolver().Answer(Domain, RealIp, "127.0.0.1");

        var answer = await new CombinedDnsResolver(servers, windows).ResolveAsync(Domain);

        Assert.Equal(new[] { RealIp, "127.0.0.1" }, answer.Addresses.Select(a => a.ToString()));
        Assert.Null(answer.Error);
    }

    [Fact]
    public async Task Combined_ignores_a_failing_resolver_when_another_answers()
    {
        var answer = await new CombinedDnsResolver(
            new FakeResolver().Fail(Domain, "timeout"),
            new FakeResolver().Answer(Domain, RealIp)).ResolveAsync(Domain);

        Assert.Single(answer.Addresses);
        Assert.Null(answer.Error);
    }

    [Fact]
    public async Task Combined_reports_every_error_when_nobody_answers()
    {
        var answer = await new CombinedDnsResolver(
            new FakeResolver().Fail(Domain, "first"),
            new FakeResolver().Fail(Domain, "second")).ResolveAsync(Domain);

        Assert.Empty(answer.Addresses);
        Assert.Equal("first; second", answer.Error);
    }

    [Fact]
    public async Task Diagnosis_reports_poisoning_that_only_windows_sees()
    {
        var system = new CombinedDnsResolver(
            new FakeResolver().Answer(Domain, RealIp),
            new FakeResolver().Answer(Domain, "127.0.0.1"));
        var probe = new FakeProbe().Server(RealIp, 30, TlsOutcome.Reset, TlsOutcome.Ok);

        var result = await new DomainDiagnoser(system, new FakeResolver().Answer(Domain, RealIp), probe).DiagnoseAsync(Domain);

        Assert.Equal(BlockKind.DnsAndSni, result.Kind);
    }

    [Fact]
    public void Windows_records_are_read_across_the_list_skipping_other_types()
    {
        var a = Record(DnsWire.TypeA, IPAddress.Parse("127.0.0.1").GetAddressBytes(), IntPtr.Zero);
        var cname = Record(5, new byte[16], a);
        var aaaa = Record(DnsWire.TypeAaaa, IPAddress.IPv6Loopback.GetAddressBytes(), cname);
        try
        {
            Assert.Equal(new[] { IPAddress.IPv6Loopback, IPAddress.Loopback }, WindowsDnsResolver.ReadAddresses(aaaa));
            Assert.Empty(WindowsDnsResolver.ReadAddresses(IntPtr.Zero));
        }
        finally
        {
            foreach (var record in new[] { a, cname, aaaa }) Marshal.FreeHGlobal(record);
        }
    }

    // Lays out a native DNS_RECORD by hand: pNext, pName, wType, wDataLength, Flags, dwTtl, dwReserved, Data.
    private static IntPtr Record(ushort type, byte[] data, IntPtr next)
    {
        int header = 2 * IntPtr.Size + 16;
        var record = Marshal.AllocHGlobal(header + data.Length);
        Marshal.Copy(new byte[header], 0, record, header);
        Marshal.WriteIntPtr(record, next);
        Marshal.WriteInt16(record, 2 * IntPtr.Size, (short)type);
        Marshal.Copy(data, 0, record + header, data.Length);
        return record;
    }
}
