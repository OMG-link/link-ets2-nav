using LinkEts2Nav.Core;
namespace LinkEts2Nav.UnitTests;

[Trait("Group", "Maneuvers")]
public sealed class NavigationDistanceWordingTests
{
    [Theory]
    [InlineData(999,"沿当前道路，继续行驶九百五十米")]
    [InlineData(1250,"沿当前道路，继续行驶一点二公里")]
    [InlineData(2650,"沿当前道路，继续行驶二点六公里")]
    [InlineData(9876,"沿当前道路，继续行驶九点八公里")]
    [InlineData(10000,"沿当前道路，继续行驶十公里")]
    [InlineData(10849,"沿当前道路，继续行驶十公里")]
    [InlineData(12345,"沿当前道路，继续行驶十二公里")]
    public void LongDistancesUseCoarserRounding(double distance,string expected)=>Assert.Equal(expected,NavigationPrompts.Continue(distance));
    [Theory]
    [InlineData(50,"五十米后，左转")][InlineData(950,"九百五十米后，左转")]
    [InlineData(1000,"一公里后，左转")][InlineData(1500,"一点五公里后，左转")]
    [InlineData(1750,"一点七五公里后，左转")][InlineData(2000,"两公里后，左转")]
    public void DistanceWordingUsesAfterAndSwitchesToKilometers(int meters,string expected)
    {
        Assert.Equal(expected,NavigationPrompts.AtDistance(ManeuverKind.TurnLeft,meters));
        Assert.Equal(expected,LinkEts2Nav.Speech.SpeechPack.NavigationDistance(meters)+"后，左转");
    }
    [Theory]
    [InlineData(200,"两百米后，左转")][InlineData(250,"两百五十米后，左转")][InlineData(2000,"两公里后，左转")]
    public void IntegersUseLiang(int meters,string expected)=>Assert.Equal(expected,NavigationPrompts.AtDistance(ManeuverKind.TurnLeft,meters));
    [Theory]
    [InlineData(1200,"一点二公里")][InlineData(2100,"二点一公里")][InlineData(2200,"二点二公里")]
    public void FractionsRetainEr(int meters,string expected)=>Assert.Equal("沿当前道路，继续行驶"+expected+"",NavigationPrompts.Continue(meters));
}
