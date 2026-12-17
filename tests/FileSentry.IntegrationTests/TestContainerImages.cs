using DotNet.Testcontainers.Images;
using Docker.DotNet.Models;

namespace FileSentry.IntegrationTests;

internal static class TestContainerImages
{
    public const string PostgreSql = "postgres:17";

    public const string ClamAv = "clamav/clamav:1.4_base";

    // CI pre-pulls digest-pinned images and tags them with the references above. Requiring
    // pre-pulled images there prevents Testcontainers from silently pulling a floating tag.
    public static Func<ImageInspectResponse, bool> PullPolicy =>
        string.Equals(
            Environment.GetEnvironmentVariable("FILESENTRY_TEST_REQUIRE_PREPULLED_IMAGES"),
            "true",
            StringComparison.OrdinalIgnoreCase)
            ? DotNet.Testcontainers.Images.PullPolicy.Never
            : DotNet.Testcontainers.Images.PullPolicy.Missing;
}
