using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using VerbaFlow.Core.Domain;
using VerbaFlow.Infrastructure.Export;
using VerbaFlow.Infrastructure.Services;
using VerbaFlow.Infrastructure.StandIns;

namespace VerbaFlow.Tests.Services;

/// <summary>Links in an email that let people outside VerbaFlow watch or download a recording (owner asked 2026-12-09).</summary>
public class RecordingShareTests
{
    private static string BodyOf(string eml) => System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(
        eml.Split("Content-Transfer-Encoding: base64\r\n\r\n")[1].Split("\r\n--")[0].Replace("\r\n", "")));

    private static string TokenOf(string url) => url[(url.LastIndexOf('/') + 1)..];

    [Fact]
    public async Task A_link_opens_the_recording_until_it_runs_out_and_a_wrong_secret_never_does()
    {
        using var env = new Env();
        var id = await env.ProcessedRecordingAsync();
        var shares = new RecordingShares(env.Stores, env.Clock, "https://verbaflow.example.com/", days: 30);

        var link = await shares.CreateAsync(env.Alice, id, "email", 2);
        Assert.StartsWith("https://verbaflow.example.com/watch/", link.Url);
        Assert.Equal(env.Clock.Now.AddDays(30), link.Until);
        var token = TokenOf(link.Url);
        var found = await shares.ResolveAsync(token);
        Assert.NotNull(found);
        Assert.Equal(id, found!.Item.Id);
        await using (var s = await shares.OpenAsync(found)) Assert.True(s.ReadByte() >= 0);

        // Only a hash of the secret is kept.
        var stored = Assert.Single(await env.Stores.RecordingShares.ListAsync());
        Assert.DoesNotContain(token.Split('.')[1], stored.SecretHash);

        Assert.Null(await shares.ResolveAsync(token[..^2] + (token.EndsWith("AA") ? "BB" : "AA")));
        Assert.Null(await shares.ResolveAsync("nonsense"));
        Assert.Null(await shares.ResolveAsync(null));

        env.Clock.Now = env.Clock.Now.AddDays(31);
        Assert.Null(await shares.ResolveAsync(token));
        var ev = await env.Stores.Audit.ListAsync(id);
        Assert.Contains(ev, e => e.Type == "recording.shared" && e.Details.Contains("\"recipients\":2"));
        Assert.True((await env.Stores.Audit.VerifyAsync()).Ok);
    }

    [Fact]
    public async Task Stopping_a_link_or_deleting_the_recording_ends_it_and_only_people_who_may_download_can_share()
    {
        using var env = new Env();
        var id = await env.ProcessedRecordingAsync();
        var shares = new RecordingShares(env.Stores, env.Clock, "http://localhost:5044");
        Assert.True(shares.OnlyThisComputer);
        await Assert.ThrowsAsync<ForbiddenException>(() => shares.CreateAsync(env.Bob, id, "email", 1));

        var first = await shares.CreateAsync(env.Alice, id, "email", 1);
        var second = await shares.CreateAsync(env.Alice, id, "email-draft", 0);
        var rows = await shares.ListAsync(env.Alice, id);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.True(r.Works));

        await shares.StopAsync(env.Carol, id, first.Id);
        Assert.Null(await shares.ResolveAsync(TokenOf(first.Url)));
        Assert.NotNull(await shares.ResolveAsync(TokenOf(second.Url)));
        Assert.Contains(await env.Stores.Audit.ListAsync(id), e => e.Type == "recording.share_stopped");

        await env.Meeting.DeleteAsync(env.Alice, id, "No longer needed");
        Assert.Null(await shares.ResolveAsync(TokenOf(second.Url)));
    }

    [Fact]
    public async Task An_email_with_the_link_ticked_carries_it_and_the_history_says_so()
    {
        using var env = new Env();
        var id = await env.ProcessedRecordingAsync();
        var outbox = Path.Combine(env.Dir, "outbox");
        var shares = new RecordingShares(env.Stores, env.Clock, "https://verbaflow.example.com");
        var exports = new ExportService(env.Stores, env.Clock, new StandInEmailSender(outbox), env.Reporter, shares: shares);

        await exports.EmailAsync(env.Alice, id, "pdf", "board@example.com", null, withRecording: true);
        var eml = File.ReadAllText(Assert.Single(Directory.GetFiles(outbox, "*.eml")));
        var link = Assert.Single(await env.Stores.RecordingShares.ListAsync());
        Assert.Contains($"https://verbaflow.example.com/watch/{link.Id:N}.", BodyOf(eml));
        Assert.Contains("recordingLink", (await env.Stores.Audit.ListAsync(id)).Single(e => e.Type == "item.emailed").Details);

        // A draft email can carry it too; without the tick, no link is made.
        var draft = await exports.DraftAsync(env.Alice, id, "pdf", null, withRecording: true);
        Assert.Contains("Watch or download the recording here", BodyOf(System.Text.Encoding.UTF8.GetString(draft.Content)));
        await exports.DraftAsync(env.Alice, id, "pdf");
        Assert.Equal(2, (await env.Stores.RecordingShares.ListAsync()).Count);
    }

    [Fact]
    public async Task The_watch_page_and_the_file_open_without_signing_in_and_a_bad_link_gets_a_plain_sentence()
    {
        var dir = Directory.CreateTempSubdirectory("verbaflow-share-").FullName;
        try
        {
            using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            {
                b.UseEnvironment("Development");
                b.UseSetting("VerbaFlow:DataDir", dir);
                foreach (var k in new[] { "Speech:Endpoint", "Speech:Key", "OpenAI:Endpoint", "OpenAI:Key", "Entra:TenantId", "Entra:ClientId", "Database:ConnectionString" })
                    b.UseSetting(k, "");
                b.UseSetting("Billing:OrganisationPlan", "basic");
                b.UseSetting("Meet:Worker", "false");
            });
            using var http = host.CreateClient();
            http.DefaultRequestHeaders.Add("X-Dev-User", "alice");
            var form = new MultipartFormDataContent
            {
                { new ByteArrayContent(new byte[4000]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "file", "board.wav" },
                { new StringContent("Board <meeting>"), "name" }, { new StringContent("true"), "rightsConfirmed" }, { new StringContent("meeting"), "mode" },
                { new StringContent("en-GB"), "spokenLanguages" }, { new StringContent("1000"), "lengthMs" },
            };
            var made = await http.PostAsync("/api/items/imports", form);
            Assert.Equal(HttpStatusCode.OK, made.StatusCode);
            var id = (await made.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

            var stores = host.Services.GetRequiredService<Stores>();
            var alice = (await stores.Users.ListAsync()).Single(u => u.Name.StartsWith("Alice"));
            var link = await host.Services.GetRequiredService<RecordingShares>().CreateAsync(alice, id, "email", 1);
            var path = new Uri(link.Url).AbsolutePath;

            using var outsider = host.CreateClient(); // no sign-in at all
            var page = await outsider.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            var html = await page.Content.ReadAsStringAsync();
            Assert.Contains("Board &lt;meeting&gt;", html);
            Assert.Contains("<audio", html);
            Assert.Equal("no-referrer", page.Headers.GetValues("Referrer-Policy").Single());

            var file = await outsider.GetAsync(path.Replace("/watch/", "/api/shared/") + "?download=1");
            Assert.True(file.StatusCode == HttpStatusCode.OK, string.Join("\n", (await stores.SupportErrors.ListAsync()).Select(e => e.Detail)));
            Assert.Equal(4000, (await file.Content.ReadAsByteArrayAsync()).Length);
            Assert.Equal("Board _meeting_.wav", file.Content.Headers.ContentDisposition?.FileNameStar ?? file.Content.Headers.ContentDisposition?.FileName?.Trim('"'));

            var listed = await http.GetFromJsonAsync<JsonElement>($"/api/items/{id}/shares");
            Assert.True(listed.GetProperty("onlyThisComputer").GetBoolean());
            Assert.Equal(1, listed.GetProperty("links").GetArrayLength());
            Assert.Equal(HttpStatusCode.NoContent, (await http.PostAsync($"/api/items/{id}/shares/{link.Id}/stop", null)).StatusCode);

            var gone = await outsider.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
            Assert.Contains("This link no longer works", await gone.Content.ReadAsStringAsync());
            var history = (await stores.Audit.ListAsync(id)).Select(e => e.Type).ToList();
            Assert.Contains("recording.share_opened", history);
            Assert.Contains("recording.share_stopped", history);
        }
        finally { try { Directory.Delete(dir, true); } catch { /* best effort */ } }
    }
}
