using System.Net;
using Codale.Agents.Providers;

namespace Codale.Agents.Tests;

public sealed class ProviderModelCatalogTests
{
    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body) };

    private static ByokProvider Endpoint(string key = "sk-test") =>
        new() { Name = "Gateway", BaseUrl = "https://gw.example/v1/", ApiKey = key, FlashModel = "fast-1", ProModel = "smart-1" };

    [Fact]
    public async Task Every_listed_model_is_returned_and_one_request_is_shared()
    {
        var handler = new FakeHandler(_ => Json("""{"data":[{"id":"fast-1"},{"id":"smart-1"},{"id":"coder-2","context_length":128000},{"id":"vision-3"}]}"""));
        var catalog = new ProviderModelCatalog(handler);
        var provider = Endpoint();

        var first = await catalog.ListAsync(provider);
        var second = await catalog.ListAsync(provider);

        Assert.Null(first.Error);
        Assert.Equal(["coder-2", "fast-1", "smart-1", "vision-3"], first.Models.Select(m => m.Id).Order());
        Assert.Equal(128000, first.Models.Single(m => m.Id == "coder-2").ContextWindow);
        Assert.Same(first, second);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://gw.example/v1/models", request.RequestUri!.ToString());
        Assert.Equal("Bearer sk-test", request.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task Fresh_or_another_key_asks_again_and_a_failure_is_not_kept()
    {
        var fail = true;
        var handler = new FakeHandler(_ => fail ? Json("nope", HttpStatusCode.InternalServerError) : Json("""{"data":[{"id":"a"}]}"""));
        var catalog = new ProviderModelCatalog(handler);

        var failed = await catalog.ListAsync(Endpoint());
        Assert.NotNull(failed.Error);
        Assert.Empty(failed.Models);

        fail = false;
        Assert.Equal(["a"], (await catalog.ListAsync(Endpoint())).Models.Select(m => m.Id));
        await catalog.ListAsync(Endpoint(), fresh: true);
        await catalog.ListAsync(Endpoint("sk-other"));
        Assert.Equal(4, handler.Requests.Count);
    }

    [Fact]
    public async Task An_anthropic_only_endpoint_without_a_list_says_so_and_an_account_lists_nothing()
    {
        var handler = new FakeHandler(_ => Json("", HttpStatusCode.NotFound));
        var catalog = new ProviderModelCatalog(handler);

        var result = await catalog.ListAsync(new ByokProvider { Name = "A", AnthropicBaseUrl = "https://a.example", ApiKey = "k" });
        Assert.True(result.Unlisted);
        Assert.Equal("https://a.example/v1/models", handler.Requests.Single().RequestUri!.ToString());
        Assert.Equal("k", handler.Requests.Single().Headers.GetValues("x-api-key").Single());

        var account = await catalog.ListAsync(new ByokProvider { Name = "Me", IsAccount = true, BaseUrl = "https://x" });
        Assert.Empty(account.Models);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Metadata_is_scoped_to_the_protocol_in_use()
    {
        var handler = new FakeHandler(request => request.Headers.Contains("anthropic-version")
            ? Json("""{"data":[{"id":"shared","max_input_tokens":64000,"max_tokens":4096}]}""")
            : Json("""{"data":[{"id":"shared","context_length":128000,"pricing":{"prompt":"0","completion":"0"}}]}"""));
        var catalog = new ProviderModelCatalog(handler);
        var provider = Endpoint();
        provider.AnthropicBaseUrl = provider.BaseUrl;

        await catalog.ListAsync(provider, cli: "claude");
        await catalog.ListAsync(provider, cli: "codex");

        Assert.Equal(64000, catalog.FindCached(provider, "shared", "claude")?.ContextWindow);
        Assert.Equal(128000, catalog.FindCached(provider, "shared", "codex")?.ContextWindow);
        Assert.Equal(2, handler.Requests.Count);
    }
}
