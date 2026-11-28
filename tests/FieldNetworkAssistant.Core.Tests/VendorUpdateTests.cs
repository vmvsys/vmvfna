using System.Net;
using System.Text;
using FieldNetworkAssistant.Core.Net;
using FieldNetworkAssistant.Core.Vendors;

namespace FieldNetworkAssistant.Core.Tests;

public class VendorUpdateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Handler(Func<Uri, (HttpStatusCode, string)> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = respond(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private static string Registry(int largeEntries)
    {
        var csv = new StringBuilder("Registry,Assignment,Organization Name,Organization Address\n");
        for (var i = 0; i < largeEntries; i++)
        {
            csv.Append($"MA-L,{0x100000 + (i * 4):X6},Vendor {i},x\n");
        }

        return csv.ToString();
    }

    [Fact]
    public async Task A_complete_download_replaces_the_database()
    {
        using var dir = new TempDirectory();
        var service = new VendorService(dir.File("oui.tsv.gz"));
        var requested = new List<string>();
        using var client = new HttpClient(new Handler(uri =>
        {
            requested.Add(uri.ToString());
            return (HttpStatusCode.OK, Registry(uri.AbsolutePath.EndsWith("/oui.csv") ? 10001 : 0));
        }));

        Assert.Equal(10001, await service.UpdateFromIeeeAsync(client, Ct));

        Assert.Equal(4, requested.Count);
        Assert.All(requested, u => Assert.StartsWith("https://standards-oui.ieee.org/", u));
        Assert.Equal("Vendor 1", new VendorService(dir.File("oui.tsv.gz")).Lookup(MacAddress.Parse("10:00:04:00:00:01")).Name);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, 5)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 20000)]
    public async Task An_incomplete_or_failed_download_keeps_the_old_database(HttpStatusCode status, int entries)
    {
        using var dir = new TempDirectory();
        var service = new VendorService(dir.File("oui.tsv.gz"));
        var before = service.Database.Count;
        using var client = new HttpClient(new Handler(_ => (status, Registry(entries))));

        await Assert.ThrowsAnyAsync<Exception>(() => service.UpdateFromIeeeAsync(client, Ct));

        Assert.Equal(before, service.Database.Count);
        Assert.False(File.Exists(dir.File("oui.tsv.gz")));
    }

    [Fact]
    public async Task Live_update_from_the_IEEE_registry()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("FNA_NET") == "1", "Set FNA_NET=1 to download the real registry.");
        using var dir = new TempDirectory();
        var service = new VendorService(dir.File("oui.tsv.gz"));
        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };

        var count = await service.UpdateFromIeeeAsync(client, Ct);

        TestContext.Current.TestOutputHelper!.WriteLine($"{count} assignments");
        Assert.True(count > 50000);
    }
}
