using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using VerbaFlow.Core.Domain;
using VerbaFlow.Infrastructure.Services;

namespace VerbaFlow.Tests.Services;

/// <summary>A recording still being converted when VerbaFlow is stopped is converted again when it starts.</summary>
public class ResumeProcessingTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("verbaflow-resume-").FullName;

    private WebApplicationFactory<Program> Host() => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
    {
        b.UseEnvironment("Development");
        b.UseSetting("VerbaFlow:DataDir", _dir);
        foreach (var k in new[] { "Speech:Endpoint", "Speech:Key", "OpenAI:Endpoint", "OpenAI:Key", "Entra:TenantId", "Entra:ClientId", "Database:ConnectionString" })
            b.UseSetting(k, "");
    });

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best effort */ } }

    private static async Task<Item> WaitIdle(Stores stores, Guid id)
    {
        for (var i = 0; i < 300; i++)
        {
            var item = await stores.RequireItemAsync(id);
            if (item.Processing != ProcessingState.Running) return item;
            await Task.Delay(100);
        }
        throw new TimeoutException("Processing did not finish.");
    }

    [Fact]
    public async Task A_recording_left_unfinished_is_converted_after_a_restart()
    {
        Guid id;
        using (var first = Host())
        {
            using var http = first.CreateClient();
            http.DefaultRequestHeaders.Add("X-Dev-User", "alice");
            var wav = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "TestData", "four-speakers.wav"));
            using var form = new MultipartFormDataContent
            {
                { new ByteArrayContent(wav) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "file", "meeting.wav" },
                { new StringContent("Board meeting"), "name" }, { new StringContent("true"), "rightsConfirmed" },
                { new StringContent("en-GB"), "spokenLanguages" }, { new StringContent("10000"), "lengthMs" },
            };
            var res = await http.PostAsync("/api/items/imports", form);
            res.EnsureSuccessStatusCode();
            id = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            var stores = first.Services.GetRequiredService<Stores>();
            var item = await WaitIdle(stores, id);
            // As if VerbaFlow had been stopped part way through converting it.
            typeof(Item).GetProperty(nameof(Item.Processing))!.SetValue(item, ProcessingState.Running);
            await stores.Items.UpsertAsync(id, item);
        }
        using var second = Host();
        _ = second.CreateClient(); // starts the server and its workers
        var again = second.Services.GetRequiredService<Stores>();
        var done = await WaitIdle(again, id);
        Assert.Equal(ProcessingState.Idle, done.Processing);
        var history = await again.Audit.ListAsync();
        Assert.Contains(history, e => e.ItemId == id && e.Type == "processing.resumed");
        Assert.True(history.Count(e => e.ItemId == id && e.Type == "processing.completed") >= 2);
    }
}
