using Moonfin.Server.Services;
using Xunit;

namespace Moonfin.Server.Tests;

public class EpisodeRequestsMaintenanceTests
{
    [Theory]
    [InlineData("3.1.190.6", "3.1.1")]
    [InlineData("3.2.90.12", "3.2.0")]
    [InlineData("3.10.1290.1", "3.10.12")]
    public void ForkVersionsNameTheirUpstreamVersion(string fork, string upstream)
    {
        Assert.Equal(upstream, EpisodeRequestsMaintenanceService.UpstreamVersionOf(Version.Parse(fork)));
    }

    [Theory]
    [InlineData("3.1.1.0")]
    [InlineData("3.1.150.2")]
    public void OtherVersionsHaveNoUpstreamVersion(string version)
    {
        Assert.Null(EpisodeRequestsMaintenanceService.UpstreamVersionOf(Version.Parse(version)));
    }
}
