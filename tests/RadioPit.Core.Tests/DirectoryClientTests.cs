using System.Net;
using RadioPit.Core.Directory;
using Xunit;

namespace RadioPit.Core.Tests;

public class DirectoryClientTests
{
    sealed class Recorder(Func<string, string> reply) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply(request.RequestUri.PathAndQuery), System.Text.Encoding.UTF8, "application/json") });
        }
    }

    static (DirectoryClient Client, Recorder Rec) Make(Func<string, string> reply)
    {
        var rec = new Recorder(reply);
        return (new DirectoryClient(new HttpClient(rec) { BaseAddress = new Uri("https://api.example.test/") }), rec);
    }

    [Fact]
    public async Task Search_sends_tag_list_language_and_bitrate()
    {
        var (c, rec) = Make(_ => "[]");
        await c.SearchAsync(new DirectoryClient.Query(TagList: "jazz,lossless", Language: "german", BitrateMin: 192, Order: "name", Reverse: false));
        var p = Assert.Single(rec.Paths);
        Assert.Contains("tagList=jazz%2Clossless", p);
        Assert.Contains("language=german", p);
        Assert.Contains("bitrateMin=192", p);
        Assert.Contains("order=name", p);
        Assert.Contains("reverse=false", p);
        Assert.DoesNotContain("&tag=", p);
    }

    [Fact]
    public async Task Facet_filter_uses_the_server_side_name_match_and_caches_per_filter()
    {
        var (c, rec) = Make(_ => """[{"name":"jazz","stationcount":900}]""");
        var all = await c.FacetAsync("tags", 100);
        var jazz1 = await c.FacetAsync("tags", 100, "jazz");
        var jazz2 = await c.FacetAsync("tags", 100, "JAZZ");
        Assert.Single(all); Assert.Single(jazz1); Assert.Single(jazz2);
        Assert.Equal(2, rec.Paths.Count);                         // the second "jazz" came from the cache
        Assert.StartsWith("/json/tags/jazz?", rec.Paths[1]);
    }

    [Fact]
    public async Task Lookup_tries_the_other_scheme_and_remembers_the_answer()
    {
        var (c, rec) = Make(p => p.Contains("url=http%3A%2F%2F") ? """[{"stationuuid":"u1","name":"Found FM","url":"http://s.test/live"}]""" : "[]");
        var d = await c.LookupAsync("https://s.test/live");
        Assert.Equal("Found FM", d?.Name);
        Assert.Equal(2, rec.Paths.Count);                         // https first, then the http twin
        await c.LookupAsync("https://s.test/live");
        Assert.Equal(2, rec.Paths.Count);                         // remembered
    }

    [Fact]
    public async Task Lookup_of_an_unknown_stream_is_null_and_remembered()
    {
        var (c, rec) = Make(_ => "[]");
        Assert.Null(await c.LookupAsync("https://nowhere.test/x"));
        Assert.Null(await c.LookupAsync("https://nowhere.test/x"));
        Assert.Equal(2, rec.Paths.Count);
    }
}
