using Vinette.Api.Calendar;
using Vinette.Core.Calendar;

namespace Vinette.Api.Tests;

/// <summary>VIN-258: the zones events are written in are known on the machine that runs the tests (and so on the CI image), or the calendar would read them as UTC.</summary>
public sealed class ZoneDataTests
{
    [Theory]
    [InlineData("Europe/Moscow")]
    [InlineData("America/New_York")]
    [InlineData("Asia/Yerevan")]
    public void The_Zone_Files_Of_The_Machine_Know_The_Iana_Names(string name)
    {
        var zone = ICalCodec.FindZone(name);

        Assert.NotNull(zone);
        Assert.True(ZoneData.IsInstalled());
    }

    [Fact]
    public void An_Event_In_Moscow_Time_Is_Not_Read_As_Utc()
    {
        var moscow = ICalCodec.FindZone("Europe/Moscow")!;

        Assert.Equal(TimeSpan.FromHours(3), moscow.GetUtcOffset(new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc)));
    }
}
