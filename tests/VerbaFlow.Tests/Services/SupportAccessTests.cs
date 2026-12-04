using Microsoft.Extensions.Configuration;
using VerbaFlow.Api;
using VerbaFlow.Core.Domain;

namespace VerbaFlow.Tests.Services;

public class SupportAccessTests
{
    private static User U(string email, bool admin = true, bool support = false, bool individual = false, Guid? org = null) =>
        new(Guid.NewGuid(), "A", email, admin, Capability.None, null, support, Individual: individual, OrganisationId: org);

    [Fact]
    public void Named_people_of_this_organisation_see_support_errors_and_nobody_else()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Support:ErrorViewers"] = " Owner@Firm.example ; other@firm.example" }).Build();
        var access = SupportAccess.From(config);
        Assert.Equal(2, access.Count);
        Assert.True(access.SeesErrors(U("owner@firm.example")));
        Assert.True(access.SeesErrors(U("x@y.test", admin: false, support: true)));
        Assert.False(access.SeesErrors(U("someone@firm.example")));                       // an admin not named
        Assert.False(access.SeesErrors(U("owner@firm.example", individual: true)));       // a personal account with that address
        Assert.False(access.SeesErrors(U("owner@firm.example", org: Guid.NewGuid())));    // another organisation
        Assert.False(SupportAccess.From(new ConfigurationBuilder().Build()).SeesErrors(U("owner@firm.example")));
    }
}
