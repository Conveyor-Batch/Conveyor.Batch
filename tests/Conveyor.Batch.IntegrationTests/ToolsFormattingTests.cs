using Conveyor.Batch.Tools;

namespace Conveyor.Batch.IntegrationTests;

public sealed class ToolsFormattingTests
{
    private const string Json = """{"date":"2027-01-01","token":"s3cret"}""";

    [Theory]
    [InlineData(Json, false, "date=***, token=***")]
    [InlineData(Json, true, "date=2027-01-01, token=s3cret")]
    [InlineData("{}", false, "(none)")]
    public void FormatParameters_HidesValues_UnlessAsked(string json, bool showValues, string expected) =>
        Assert.Equal(expected, Formatting.FormatParameters(json, showValues));
}
