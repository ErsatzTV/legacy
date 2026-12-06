using ErsatzTV.Infrastructure.Health.Checks;
using NUnit.Framework;
using Shouldly;

namespace ErsatzTV.Infrastructure.Tests.Health;

[TestFixture]
public class FFmpegVersionHealthCheckTests
{
    private static readonly FFmpegPin ReleasePin = FFmpegPin.Parse("""{ "tag": "8.1.2-6" }""");

    private static readonly FFmpegPin DevelopPin =
        FFmpegPin.Parse("""{ "tag": "8.1.2-1dee3b3b-develop", "last_release": "8.1.2-6" }""");

    [TestCase("n8.1.2-etv.5", FFmpegVersionStatus.Current)]
    [TestCase("8.1.2-etv.7", FFmpegVersionStatus.Current)]
    [TestCase("n8.1.2-etv.4", FFmpegVersionStatus.NotCurrent)]
    [TestCase("n8.1.2-etv.dev.1dee3b3b", FFmpegVersionStatus.OtherDevelop)]
    [TestCase("n8.1.1-etv.6", FFmpegVersionStatus.NotCurrent)]
    [TestCase("n8.1.2", FFmpegVersionStatus.NotCurrent)]
    [TestCase("7.1.1", FFmpegVersionStatus.TooOld)]
    public void Release_pin(string version, FFmpegVersionStatus expected) =>
        FFmpegVersionHealthCheck.Classify(ReleasePin, version).ShouldBe(expected);

    [TestCase("n8.1.2-etv.dev.1dee3b3b", FFmpegVersionStatus.Current)]
    [TestCase("n8.1.2-etv.dev.00000000", FFmpegVersionStatus.OtherDevelop)]
    [TestCase("n8.1.2-etv.7", FFmpegVersionStatus.Current)]
    [TestCase("n8.1.2-etv.6", FFmpegVersionStatus.NotCurrent)]
    [TestCase("n8.1.2-etv.5", FFmpegVersionStatus.NotCurrent)]
    [TestCase("7.1.1", FFmpegVersionStatus.TooOld)]
    public void Develop_pin(string version, FFmpegVersionStatus expected) =>
        FFmpegVersionHealthCheck.Classify(DevelopPin, version).ShouldBe(expected);

    [TestCase("n9.1-etv.1", FFmpegVersionStatus.Current)]
    [TestCase("n9.1-etv.2", FFmpegVersionStatus.Current)]
    [TestCase("n9.1-etv.0", FFmpegVersionStatus.NotCurrent)]
    [TestCase("n9.1-etv.dev.1dee3b3b", FFmpegVersionStatus.OtherDevelop)]
    [TestCase("n9.1.1-etv.1", FFmpegVersionStatus.NotCurrent)]
    [TestCase("n8.1.2-etv.12", FFmpegVersionStatus.NotCurrent)]
    public void New_series_release_pin(string version, FFmpegVersionStatus expected) =>
        FFmpegVersionHealthCheck.Classify(FFmpegPin.Parse("""{ "tag": "9.1-1" }"""), version).ShouldBe(expected);

    // the first develop builds of a series follow the previous series' last release
    [TestCase("n9.1-etv.dev.1dee3b3b", FFmpegVersionStatus.Current)]
    [TestCase("n9.1-etv.dev.00000000", FFmpegVersionStatus.OtherDevelop)]
    [TestCase("n9.1-etv.1", FFmpegVersionStatus.Current)]
    [TestCase("n8.1.2-etv.12", FFmpegVersionStatus.NotCurrent)]
    public void New_series_develop_pin(string version, FFmpegVersionStatus expected) =>
        FFmpegVersionHealthCheck.Classify(
                FFmpegPin.Parse("""{ "tag": "9.1-1dee3b3b-develop", "last_release": "8.1.2-12" }"""),
                version)
            .ShouldBe(expected);

    [Test]
    public void Minimum_release_parses() =>
        FFmpegPin.Parse($$"""{ "tag": "{{FFmpegVersionHealthCheck.MinimumRelease}}" }""").IsDevelop.ShouldBeFalse();

    [TestCase("""{ "tag": "8.1.2-1dee3b3b-develop" }""")]
    [TestCase("""{ "tag": "8.1.2-1dee3b3b-develop", "last_release": "8.1.2-1dee3b3b-develop" }""")]
    [TestCase("""{ "tag": "9.1-1dee3b3b", "last_release": "8.1.2-12" }""")]
    [TestCase("""{ "tag": "latest" }""")]
    public void Rejects_bad_pin(string json) =>
        Should.Throw<InvalidOperationException>(() => FFmpegPin.Parse(json));

    [Test]
    public void Embeds_repository_pin() => FFmpegPin.Bundled.Value.Tag.ShouldNotBeNullOrWhiteSpace();
}
