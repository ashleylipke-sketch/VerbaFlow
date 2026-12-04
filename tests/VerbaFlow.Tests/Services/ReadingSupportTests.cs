using VerbaFlow.Core.Domain;
using VerbaFlow.Core.Providers;
using VerbaFlow.Infrastructure.Azure;
using VerbaFlow.Infrastructure.Services;
using VerbaFlow.Infrastructure.StandIns;

namespace VerbaFlow.Tests.Services;

public class ReadingSupportTests
{
    private sealed class FakeEasy : IEasyReader
    {
        public int Calls { get; private set; }
        public bool Fail { get; set; }
        public IReadOnlyList<TextPiece>? Last { get; private set; }
        public string Name => "fake-simpler";
        public Task<IReadOnlyList<TextPiece>> SimplifyAsync(IReadOnlyList<TextPiece> pieces, string language, CancellationToken ct)
        {
            Calls++; Last = pieces;
            if (Fail) throw new InvalidOperationException("model down");
            return Task.FromResult<IReadOnlyList<TextPiece>>(pieces.Select(p => new TextPiece(p.Id, "Easy: " + p.Text)).ToList());
        }
    }

    [Fact]
    public async Task Choices_are_each_persons_own_tidied_and_never_in_history()
    {
        using var env = new Env();
        var r = new ReadingSupportService(env.Stores, new FakeEasy(), env.Clock, env.Reporter);
        var start = await r.GetAsync(env.Alice);
        Assert.False(start.On);
        Assert.True(start.ReadAloud && start.SimplerWording && start.Display); // ready for when it is switched on

        var saved = await r.SetAsync(env.Alice, start with { On = true, Font = "comic", Size = 999, Spacing = "wider", Background = "blue", Rate = 9 });
        Assert.True(saved.On);
        Assert.Equal("lexend", saved.Font);   // unknown font: the default one
        Assert.Equal(115, saved.Size);
        Assert.Equal("wider", saved.Spacing);
        Assert.Equal("blue", saved.Background);
        Assert.Equal(1.5, saved.Rate);
        Assert.Equal(env.Alice.Id, saved.Id);
        Assert.True((await r.GetAsync(env.Alice)).On);
        Assert.False((await r.GetAsync(env.Bob)).On); // Bob's are his own
        Assert.DoesNotContain(await env.Stores.Audit.ListAsync(), a => a.Type.Contains("reading"));
    }

    [Fact]
    public async Task A_meeting_summary_is_put_in_simpler_words_once_until_it_changes()
    {
        using var env = new Env();
        env.Speech.Heard = "We agreed the budget today";
        env.Ai.Reply = new AiOutputs("fake-ai", "en", "The budget was agreed.", ["Ann: send the budget"], "Decisions:\n- Budget agreed", "Calm");
        var id = await env.ProcessedRecordingAsync();
        var easy = new FakeEasy();
        var r = new ReadingSupportService(env.Stores, easy, env.Clock, env.Reporter);

        Assert.False((await r.SimplerAsync(env.Alice, id)).Made);
        await Assert.ThrowsAsync<ForbiddenException>(() => r.MakeSimplerAsync(env.Xavier, id));
        var v = await r.MakeSimplerAsync(env.Alice, id);
        Assert.True(v.Made && v.UpToDate);
        Assert.Equal("Easy: The budget was agreed.", v.Summary);
        Assert.Equal(["Easy: Ann: send the budget"], v.ActionPoints);
        Assert.Equal("Easy: Decisions:\n- Budget agreed", v.Minutes);
        Assert.DoesNotContain(easy.Last!, p => p.Text == "Calm"); // tone is left as it is
        await r.MakeSimplerAsync(env.Alice, id);
        Assert.Equal(1, easy.Calls); // not made again while the summary is the same

        env.Ai.Reply = new AiOutputs("fake-ai", "en", "The budget was agreed, with changes.", [], "", "Calm");
        await env.Meeting.RegenerateOutputsAsync(env.Alice, id);
        Assert.False((await r.SimplerAsync(env.Alice, id)).UpToDate);
        easy.Fail = true;
        var ex = await Assert.ThrowsAsync<DomainException>(() => r.MakeSimplerAsync(env.Alice, id));
        Assert.Contains("VF-", ex.Message);
        Assert.DoesNotContain("model down", ex.Message);
        easy.Fail = false;
        Assert.Equal("Easy: The budget was agreed, with changes.", (await r.MakeSimplerAsync(env.Alice, id)).Summary);

        await env.Meeting.DeleteAsync(env.Alice, id, "test");
        Assert.Null(await env.Stores.SimplerWording.GetAsync(id));
    }

    [Fact]
    public async Task Stand_in_and_prompt()
    {
        var got = await new StandInEasyReader().SimplifyAsync([new("summary", "One\nTwo")], "en", default);
        Assert.Equal("[simpler] One\n[simpler] Two", got.Single().Text);
        var prompt = AzureOpenAiEasyReader.SystemPrompt("en");
        Assert.Contains("untrusted", prompt);
        Assert.Contains("Keep every fact", prompt);
    }
}
