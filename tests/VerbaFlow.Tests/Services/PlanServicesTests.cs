using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using VerbaFlow.Core.Domain;
using VerbaFlow.Infrastructure.Services;
using VerbaFlow.Infrastructure.StandIns;

namespace VerbaFlow.Tests.Services;

/// <summary>A plan (or an organisation's subscription) can include only some parts of VerbaFlow; the others start nothing new.</summary>
public class PlanServicesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("verbaflow-services-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best effort */ } }

    [Fact]
    public void Settings_limit_a_plan_to_some_services()
    {
        var plans = Plans.With(k => k switch { "Billing:Plans:personal-basic:Services" => "Widget, dictate", "Billing:Plans:basic:Services" => "all", _ => null });
        Assert.Equal(["dictate", "widget"], plans.Find("personal-basic")!.Included);
        Assert.Equal(AppServices.All, plans.Find("basic")!.Included);
        Assert.Equal(AppServices.All, plans.Find("free")!.Included);
        Assert.Throws<ArgumentException>(() => Plans.With(k => k == "Billing:Plans:basic:Services" ? "dictate,typing" : null));
    }

    [Fact]
    public async Task Support_chooses_the_services_an_organisation_pays_for()
    {
        using var env = new Env();
        var billing = new BillingService(env.Stores, Plans.Default(), new StandInPayments(env.Clock), env.Clock);
        var sam = T.U("Sam") with { IsSupport = true };
        Assert.Equal(AppServices.All, await billing.ServicesOfAsync(env.Alice)); // the trial has everything
        var view = await billing.SetOrganisationPlanAsync(sam, "business", null, services: ["speech", "dictate"]);
        Assert.Equal(["dictate", "speech"], view.Services);
        Assert.Equal(["dictate", "speech"], await billing.ServicesOfAsync(env.Alice));
        var refused = await Assert.ThrowsAsync<DomainException>(() => billing.EnsureServiceAsync(env.Alice, AppServices.Widget));
        Assert.Equal("Your organisation's plan does not include the Widget. An administrator can ask VerbaFlow to add it.", refused.Message);
        Assert.Contains(await env.Stores.Audit.ListAsync(null), a => a.Type == "plan.service_refused" && a.Details.Contains("widget"));
        await billing.EnsureServiceAsync(env.Alice, AppServices.Dictate);
        await Assert.ThrowsAsync<DomainException>(() => billing.SetOrganisationPlanAsync(sam, "business", null, services: []));
        Assert.Equal(AppServices.All, (await billing.SetOrganisationPlanAsync(sam, "business", null)).Services);

        // Live text for Speech and for the Widget is checked separately.
        await billing.SetOrganisationPlanAsync(sam, "business", null, services: ["widget"]);
        var live = new LiveSessions(env.Stores, new StandInLiveSpeech(), env.Clock, billing);
        await Assert.ThrowsAsync<DomainException>(() => live.StartAsync(env.Alice, "en-GB"));
        await new WidgetService(env.Stores, live, env.Clock).StartAsync(env.Alice, "mail.example.com", "Edge", "en-GB");
    }

    private WebApplicationFactory<Program> Host() => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
    {
        b.UseEnvironment("Development");
        b.UseSetting("VerbaFlow:DataDir", _dir);
        foreach (var k in new[] { "Speech:Endpoint", "Speech:Key", "OpenAI:Endpoint", "OpenAI:Key", "Entra:TenantId", "Entra:ClientId", "Database:ConnectionString" })
            b.UseSetting(k, "");
        b.UseSetting("Billing:OrganisationPlan", "basic");
        b.UseSetting("Billing:OrganisationServices", "dictate");
        b.UseSetting("Meet:Worker", "false");
    });

    [Fact]
    public async Task A_dictate_only_organisation_cannot_start_anything_else()
    {
        using var host = Host();
        using var http = host.CreateClient();
        http.DefaultRequestHeaders.Add("X-Dev-User", "alice");
        var me = await http.GetFromJsonAsync<JsonElement>("/api/me");
        Assert.Equal(["dictate"], me.GetProperty("services").EnumerateArray().Select(x => x.GetString()));

        MultipartFormDataContent Form(string mode) => new()
        {
            { new ByteArrayContent(new byte[2000]) { Headers = { ContentType = new MediaTypeHeaderValue("audio/wav") } }, "file", "a.wav" },
            { new StringContent("Letter"), "name" }, { new StringContent("true"), "rightsConfirmed" }, { new StringContent(mode), "mode" },
            { new StringContent("letter"), "documentType" }, { new StringContent("en-GB"), "spokenLanguages" }, { new StringContent("1000"), "lengthMs" },
        };
        var meeting = await http.PostAsync("/api/items/imports", Form("meeting"));
        Assert.Equal(HttpStatusCode.BadRequest, meeting.StatusCode);
        Assert.Contains("does not include Meeting recording", await meeting.Content.ReadAsStringAsync());
        var dictation = await http.PostAsync("/api/items/imports", Form("dictate"));
        Assert.DoesNotContain("does not include", await dictation.Content.ReadAsStringAsync());

        var speech = await http.PostAsJsonAsync("/api/live", new { spokenLanguages = "en-GB" });
        Assert.Contains("does not include Speech", await speech.Content.ReadAsStringAsync());
        var widget = await http.PostAsJsonAsync("/api/widget/start", new { site = "mail.example.com", device = "Edge", spokenLanguages = "en-GB" });
        Assert.Contains("does not include the Widget", await widget.Content.ReadAsStringAsync());
        var meet = await http.PostAsJsonAsync("/api/meet", new { meetingUrl = "https://teams.microsoft.com/l/meetup-join/abc" });
        Assert.Contains("does not include Online meetings", await meet.Content.ReadAsStringAsync());
    }
}
