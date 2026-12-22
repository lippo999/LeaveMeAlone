using System.Net;
using System.Runtime.InteropServices;

namespace LeaveMeAlone.Services.Unblock;

/// <summary>
/// Asks Windows' own resolver (cache included), i.e. what applications actually get, but without the
/// hosts file so our own pins never mask the answer. Needed next to <see cref="SystemDnsResolver"/>:
/// observed on a Vietnamese ISP, every DNS server asked directly answered correctly while Windows
/// still intermittently returned 127.0.0.1 / ::1 for the same names.
/// </summary>
public sealed class WindowsDnsResolver : IDnsResolver
{
    private const uint QueryNoHostsFile = 0x40; // DNS_QUERY_NO_HOSTS_FILE
    private const int Success = 0;
    private const int NameDoesNotExist = 9003;  // DNS_ERROR_RCODE_NAME_ERROR
    private const int NoRecords = 9501;         // DNS_INFO_NO_RECORDS
    private const int FreeRecordList = 1;       // DnsFreeRecordList
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(6);

    public async Task<DnsAnswer> ResolveAsync(string domain, CancellationToken ct = default)
    {
        var answers = await Task.WhenAll(
            QueryAsync(domain, DnsWire.TypeA, ct),
            QueryAsync(domain, DnsWire.TypeAaaa, ct)).ConfigureAwait(false);
        return DnsAnswer.Merge(answers);
    }

    // DnsQuery blocks and can't be cancelled, so a slow lookup is abandoned rather than waited for.
    private static async Task<DnsAnswer> QueryAsync(string domain, ushort type, CancellationToken ct)
    {
        try
        {
            return await Task.Run(() => Query(domain, type), ct).WaitAsync(Timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return DnsAnswer.Failed("Windows DNS: no reply");
        }
    }

    private static DnsAnswer Query(string domain, ushort type)
    {
        int status = DnsQuery(domain, type, QueryNoHostsFile, IntPtr.Zero, out var records, IntPtr.Zero);
        try
        {
            return status switch
            {
                Success => new DnsAnswer(ReadAddresses(records)),
                NameDoesNotExist or NoRecords => new DnsAnswer(Array.Empty<IPAddress>()),
                _ => DnsAnswer.Failed($"Windows DNS: error {status}"),
            };
        }
        finally
        {
            if (records != IntPtr.Zero) DnsRecordListFree(records, FreeRecordList);
        }
    }

    /// <summary>Collects the A/AAAA addresses of a native DNS_RECORD linked list (CNAMEs etc. are skipped).</summary>
    public static IReadOnlyList<IPAddress> ReadAddresses(IntPtr record)
    {
        // DNS_RECORD: pNext, pName, wType(2), wDataLength(2), Flags(4), dwTtl(4), dwReserved(4), Data.
        int typeOffset = 2 * IntPtr.Size;
        int dataOffset = typeOffset + 16;

        var result = new List<IPAddress>();
        for (; record != IntPtr.Zero; record = Marshal.ReadIntPtr(record))
        {
            int length = (ushort)Marshal.ReadInt16(record, typeOffset) switch
            {
                DnsWire.TypeA => 4,
                DnsWire.TypeAaaa => 16,
                _ => 0,
            };
            if (length == 0) continue;
            var bytes = new byte[length];
            Marshal.Copy(record + dataOffset, bytes, 0, length);
            result.Add(new IPAddress(bytes));
        }
        return result;
    }

    [DllImport("dnsapi.dll", EntryPoint = "DnsQuery_W", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DnsQuery(string name, ushort type, uint options, IntPtr extra, out IntPtr records, IntPtr reserved);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern void DnsRecordListFree(IntPtr records, int freeType);
}

/// <summary>
/// Asks several resolvers at once and merges their answers, so a forged address seen by any one of
/// them reaches <see cref="DomainDiagnoser"/>. Fails only when none of them has an address.
/// </summary>
public sealed class CombinedDnsResolver : IDnsResolver
{
    private readonly IReadOnlyList<IDnsResolver> _resolvers;

    public CombinedDnsResolver(params IDnsResolver[] resolvers) => _resolvers = resolvers;

    public async Task<DnsAnswer> ResolveAsync(string domain, CancellationToken ct = default) =>
        DnsAnswer.Merge(await Task.WhenAll(_resolvers.Select(r => r.ResolveAsync(domain, ct))).ConfigureAwait(false));
}
