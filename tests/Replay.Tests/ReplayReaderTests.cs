using LinkEts2Nav.Replay;
using static Replay.Tests.RecorderTestTools;

namespace Replay.Tests;

public sealed class ReplayReaderTests
{
    [Theory]
    [InlineData("Main", "Driver")]
    [InlineData("Driver", "Main")]
    public void LegacyAndCurrentDriverNamesAreDuplicatesInOneRecord(string first, string second)
    {
        using var temp = new TestDirectory();
        var path = temp.At("duplicate.log");
        using (var file = File.Create(path))
        {
            var record = new ReplayRecord([(first, new byte[] { 1 }), (second, new byte[] { 2 })]);
            record.Write(file, Guid.NewGuid(), 1, 37);
        }

        var error = Assert.Throws<InvalidDataException>(() => ReplayReader.Read(path).ToArray());
        Assert.Contains("第 37 帧", error.Message);
        Assert.Contains("模块名 Driver 重复", error.Message);
    }
}
