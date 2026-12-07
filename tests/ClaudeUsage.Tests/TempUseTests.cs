namespace ClaudeUsage.Tests;

/// <summary>Every test's temp space comes from the shared TestTemp (background-tools-lib tests/Shared/TestTemp.cs),
/// so a run leaves nothing in %TEMP%.</summary>
public class TempUseTests
{
    [Fact]
    public void Only_TestTemp_asks_where_the_temp_folder_is() => TestTemp.AssertNoDirectTempUse(TestTemp.ProjectFolder);
}
