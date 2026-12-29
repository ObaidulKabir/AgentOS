namespace AgentOS.Agent.Sandbox.Tests;

/// <summary>Output is cut to a limit, start and end kept (ADR-0058, decision 8).</summary>
public class CutOutputTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(499)]
    [InlineData(500)]
    [InlineData(501)]
    [InlineData(1000)]
    public void OutputWithinTheLimitIsKeptWhole(int length)
    {
        var text = string.Concat(Enumerable.Range(0, length).Select(index => (char)('a' + (index % 26))));
        var output = new CutOutput(1000);
        foreach (var part in text.Chunk(7))
        {
            output.Add(part);
        }

        Assert.Equal(text, output.ToString());
    }

    [Theory]
    [InlineData(1001)]
    [InlineData(100_000)]
    public void LongerOutputKeepsItsStartAndEndAndSaysHowMuchWasCut(int length)
    {
        var output = new CutOutput(1000);
        output.Add("START");
        output.Add(new string('x', length - 8));
        output.Add("END");
        var kept = output.ToString();
        Assert.True(kept.Length <= 1000, kept.Length.ToString());
        Assert.StartsWith("START", kept);
        Assert.EndsWith("END", kept);
        var cut = int.Parse(System.Text.RegularExpressions.Regex.Match(kept, @"\[\.\.\. (\d+) characters cut \.\.\.\]").Groups[1].Value);
        var note = $"\n[... {cut} characters cut ...]\n";
        Assert.Equal(length, kept.Length - note.Length + cut);
    }

    [Fact]
    public void TextTheJournalOrATerminalCannotHoldIsRemoved()
    {
        var output = new CutOutput(1000);
        output.Add("a\0b\u001b[31mred\r\nnext\ttab \ud83d\ude00 half\ud83d");
        Assert.Equal("ab[31mred\nnext\ttab \ud83d\ude00 half\ufffd", output.ToString());
    }

    [Fact]
    public void ACharacterPairIsNeverCutInHalf()
    {
        var output = new CutOutput(1001);
        output.Add(string.Concat(Enumerable.Repeat("\ud83d\ude00", 5000)));
        var kept = output.ToString();
        Assert.DoesNotContain(Enumerable.Range(0, kept.Length), index =>
            char.IsSurrogate(kept[index]) && !(char.IsHighSurrogate(kept[index]) && index + 1 < kept.Length && char.IsLowSurrogate(kept[index + 1]))
            && !(char.IsLowSurrogate(kept[index]) && index > 0 && char.IsHighSurrogate(kept[index - 1])));
    }
}
