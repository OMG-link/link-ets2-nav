extern alias SpeechTool;

using LinkEts2Nav.Core;
using LinkEts2Nav.Map;
using LinkEts2Nav.Runtime;
using LinkEts2Nav.Speech;
using TruckLib.ScsMap;
using Wire = SpeechTool::LinkEts2Nav.SpeechProtocol;

namespace LinkEts2Nav.UnitTests;

[Trait("Group", "CrossModule")]
[Trait("Interface", "ReplayNavigation")]
[Trait("Interface", "RuntimeSpeechPlayback")]
public sealed class TreeEtTransitionReplayTests
{
    [Fact]
    public void RouteElevenRetainsBothExecutionTemplates()
    {
        string? root = Environment.GetEnvironmentVariable("LINK_ETS2_SPEECH_TEST_GAME");
        string? packDirectory = Environment.GetEnvironmentVariable("LINK_ETS2_TREE_ET_TEST_PACK");
        Assert.SkipWhen(string.IsNullOrEmpty(root) || string.IsNullOrEmpty(packDirectory),
            "Set LINK_ETS2_SPEECH_TEST_GAME to the ETS2 installation directory and LINK_ETS2_TREE_ET_TEST_PACK to a pack with a Tree-ET company recording.");
        var pack = new SpeechPack(packDirectory, Path.GetTempPath());
        Assert.True(pack.CanSpeakName(new Wire.SpeechValues.CompanyName("Tree-ET"), _ => false));
        var token = TestContext.Current.CancellationToken;
        using var mount = new OfficialArchiveMount(OfficialArchiveMount.FindInstalledArchives(root!));
        using var data = GameDataManager.FromMountedArchives(mount, Environment.GetEnvironmentVariable("LINK_ETS2_ROUTE_TEST_SIGN_CACHE"));
        data.PrepareAssociationIndexes(token, Console.WriteLine);
        var sectors = data.GetFiles(data.MapPath[..^4]).Where(path => Path.GetExtension(path) == ".base")
            .Select(Sector.SectorCoordsFromSectorFilePath).Distinct().OrderBy(sector => sector.X).ThenBy(sector => sector.Z).ToArray();
        var (map, estimator) = RandomRouteAudit.ReadMap(new(data), sectors, token);
        var sampler = new RandomRouteSampler(map, data, token);
        var random = new Random(20261210);
        var route = sampler.Next(random, token);
        for (int sample = 2; sample <= 11; sample++) route = sampler.Next(random, token);
        Assert.Equal(0x5644CDEA150E0000UL, route.Start);
        Assert.Equal(0x573D1A1DF5AC5899UL, route.Goal);
        var input = RandomRouteAudit.BuildInput(route, 11, sampler.Draws.Draws, sampler.IsCompany(route.Start),
            sampler.IsCompany(route.Goal), map, map.Map.NormalScale, token);
        int frames = 0;
        SpeechTemplateUse? atRegressionFrame = null;
        foreach (var _ in RandomRouteAudit.Replay(input, map, estimator, map.Map.NormalScale, [], [], [], false, _ => frames++, token,
            canSpeakName: name => name is SpeechValues.CompanyName && pack.CanSpeakName(new Wire.SpeechValues.CompanyName(name.Value), _ => false),
            observePlan: plan =>
            {
                if (frames == 1372)
                    atRegressionFrame = Assert.Single(plan.Sources.SelectMany(source => source.Triggers).Select(trigger => trigger.Content?.Template),
                        template => template?.TemplateId == "Transition" && template.Text.Contains("Tree-ET", StringComparison.Ordinal));
            })) { }
        Assert.True(frames > 1372);
        Assert.NotNull(atRegressionFrame);
        Assert.StartsWith("右转，走右侧车道，然后四十米", atRegressionFrame.Text);
        Assert.EndsWith("到达Tree-ET货场附近，本次导航结束", atRegressionFrame.Text);
        Assert.Equal(2, atRegressionFrame.Resolve().OfType<NestedSpeech>().Count());
    }
}
