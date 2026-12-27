using TakeSplitter.Export;
using TakeSplitter.Models;
using Xunit;

public class NamingAndTimecodeTests
{
    private static readonly Source Source = new()
    {
        Id = "s", Name = "00012", DurationSeconds = 600, FrameRate = 25, StartTimecode = "01:00:00:00",
        RecordedAt = new DateTimeOffset(2024, 5, 1, 14, 30, 0, TimeSpan.Zero),
    };

    [Fact]
    public void Default_template_renders_date_source_and_take()
    {
        var take = new Take { Id = "t", SourceId = "s", Number = 3, StartSeconds = 65, EndSeconds = 120 };
        var name = NameTemplate.Render(NameTemplate.Default, Source, take, 7, "mp4");
        Assert.Matches(@"^\d{8}_00012_T03\.mp4$", name);
    }

    [Fact]
    public void Tokens_support_formats_and_sanitising()
    {
        var take = new Take { Id = "t", SourceId = "s", Number = 3, StartSeconds = 3725, EndSeconds = 3800, Scene = "12A", Label = "wide: good/take?" };
        var name = NameTemplate.Render("S{scene}_T{take:000}_{start}_{label}_{index:00}", Source, take, 7, ".mov");
        Assert.Equal("S12A_T003_01h02m05s_wide_ good_take_07.mov", name);
    }

    [Fact]
    public void Empty_result_falls_back_to_a_take_name()
    {
        var take = new Take { Id = "t", SourceId = "s", Number = 1 };
        Assert.Equal("take_01.mp4", NameTemplate.Render("{scene}", Source, take, 1, "mp4"));
    }

    [Theory]
    [InlineData("01:00:00:00", 65.0, 25, "01:01:05:00")]
    [InlineData("23:59:59:20", 1.0, 25, "00:00:00:20")]
    [InlineData("00:10:00;00", 2.0, 29.97, "00:10:02;00")]
    [InlineData("garbage", 2.0, 25, "garbage")]
    public void Timecode_shifts_by_seconds(string tc, double offset, double fps, string expected)
        => Assert.Equal(expected, Timecode.Shift(tc, offset, fps));
}
