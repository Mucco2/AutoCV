using System.Collections.Concurrent;
using AutoCV.Util;
using DnsClient;

namespace AutoCV.Sending;

/// <summary>
/// Tjekker i DNS, om domænet i en e-mailadresse overhovedet kan modtage mail (MX-post, ellers A-post).
/// Fanger fx stavefejl i lærepladsen.dk's kontaktdata (et manglende bogstav i domænet), før der
/// betales for en ansøgning, og før en bounce skader Gmail-kontoens omdømme.
/// En postkasse, der er nedlagt på et domæne, der findes, kan DNS ikke se. Den fanges først af bounce-tjekket.
/// </summary>
public sealed class MailDomainCheck
{
    private readonly ILookupClient? _dns;
    private readonly Func<string, CancellationToken, Task<bool?>> _lookup;
    private readonly ConcurrentDictionary<string, Task<bool?>> _cache = new(StringComparer.OrdinalIgnoreCase);

    public MailDomainCheck()
    {
        _dns = new LookupClient(new LookupClientOptions
        {
            Timeout = TimeSpan.FromSeconds(5),
            Retries = 2,
            UseCache = true,
            ThrowDnsErrors = false,
        });
        _lookup = LookupAsync;
    }

    /// <summary>Til tests: et opslag uden netværk (domæne → true/false/null).</summary>
    public MailDomainCheck(Func<string, CancellationToken, Task<bool?>> lookup) => _lookup = lookup;

    /// <summary>
    /// true = kan modtage mail; false = domænet findes ikke eller har ingen mailserver;
    /// null = DNS svarede ikke (ukendt, så adressen blokeres ikke).
    /// </summary>
    public Task<bool?> CanReceiveAsync(string email, CancellationToken ct = default)
    {
        var domain = Domains.EmailDomain(email);
        return domain is null ? Task.FromResult<bool?>(false) : _cache.GetOrAdd(domain, d => _lookup(d, ct));
    }

    private async Task<bool?> LookupAsync(string domain, CancellationToken ct)
    {
        try
        {
            var mx = await _dns!.QueryAsync(domain, QueryType.MX, cancellationToken: ct);
            if (mx.HasError) return Verdict(mx);
            var exchanges = mx.Answers.MxRecords().Select(r => r.Exchange.Value.Trim('.')).ToList();
            // "Null MX" (RFC 7505): domænet siger udtrykkeligt, at det ikke modtager mail
            if (exchanges.Count > 0) return exchanges.Any(e => e.Length > 0);

            // Ingen MX: mail leveres så til domænets A-post (RFC 5321 § 5.1)
            var a = await _dns!.QueryAsync(domain, QueryType.A, cancellationToken: ct);
            if (a.HasError) return Verdict(a);
            return a.Answers.ARecords().Any();
        }
        catch (Exception ex) when (ex is DnsResponseException or TimeoutException or System.Net.Sockets.SocketException)
        {
            return null;
        }
    }

    // NXDOMAIN betyder, at domænet ikke findes. Alle andre fejl (timeout, SERVFAIL) er ukendt.
    private static bool? Verdict(IDnsQueryResponse r) =>
        r.Header.ResponseCode == DnsHeaderResponseCode.NotExistentDomain ? false : null;
}
