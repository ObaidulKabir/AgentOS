using AgentOS.Abstractions;

namespace AgentOS.Kernel.Tests;

/// <summary>The one text of a tool call's arguments that is admitted, shown and sent (ADR-0064, points 2 and 6).</summary>
public class ToolArgumentsTests
{
    [Theory]
    [InlineData("""{}""", """{}""")]
    [InlineData(""" { "b" : [ 1 , { "c" : null } ] , "a" : true } """, """{"b":[1,{"c":null}],"a":true}""")]
    [InlineData("""{"amount":120.50,"big":12345678901234567890123,"small":1E-7}""", """{"amount":120.50,"big":12345678901234567890123,"small":1E-7}""")]
    [InlineData("""{"n\u0061me":"\u09b0\u09b9\u09bf\u09ae \/ <b> 'x' \"q\" \\"}""", """{"name":"রহিম / <b> 'x' \"q\" \\"}""")]
    [InlineData("""{"same":{"a":1},"other":{"a":1}}""", """{"same":{"a":1},"other":{"a":1}}""")]
    public void AnObjectIsWrittenBackPlainlyAndReadingItAgainChangesNothing(string text, string plain)
    {
        Assert.True(ToolArguments.TryRead(text, out var json, out var problem), problem);
        Assert.Equal(plain, json);
        Assert.True(ToolArguments.TryRead(json, out var again, out _));
        Assert.Equal(json, again);
    }

    /// <summary>A text cannot be made to look like another one: what is not seen, or turns the text around, is a code with the same meaning.</summary>
    [Theory]
    [InlineData("\u202e", "\\u202e")] // right-to-left override
    [InlineData("\u2066", "\\u2066")]
    [InlineData("\u200b", "\\u200b")] // zero-width space
    [InlineData("\u00a0", "\\u00a0")] // a space that is not one
    [InlineData("\u3164", "\\u3164")] // a letter drawn as nothing
    [InlineData("\ufe0f", "\\ufe0f")]
    [InlineData("\u2028", "\\u2028")]
    [InlineData("\u007f", "\\u007f")]
    [InlineData("\ue000", "\\ue000")]
    [InlineData("\U000e0041", "\\udb40\\udc41")] // a tag letter, outside the first plane
    public void ACharacterThatAReaderCannotSeeIsACode(string hidden, string code)
    {
        Assert.True(ToolArguments.TryRead("{\"to\":\"a" + hidden + "b\"}", out var json, out _));
        Assert.Equal("{\"to\":\"a" + code + "b\"}", json, ignoreCase: true);
        using var read = System.Text.Json.JsonDocument.Parse(json);
        Assert.Equal("a" + hidden + "b", read.RootElement.GetProperty("to").GetString());
    }

    [Theory]
    [InlineData(null, "not a JSON object")]
    [InlineData("", "not a JSON object")]
    [InlineData("SECRET", "not a JSON object")]
    [InlineData("\"SECRET\"", "not a JSON object")]
    [InlineData("[{}]", "not a JSON object")]
    [InlineData("null", "not a JSON object")]
    [InlineData("{} {}", "not a JSON object")]
    [InlineData("""{"SECRET":1,}""", "not a JSON object")]
    [InlineData("""{"to":"\ud800"}""", "not a JSON object")]
    [InlineData("""{"SECRET":1,"SECRET":1}""", "the same member twice")]
    [InlineData("""{"a":[{"SECRET":1,"\u0053ECRET":2}]}""", "the same member twice")]
    public void WhatCannotBeSentIsNamedWithoutRepeatingIt(string? text, string expected)
    {
        Assert.False(ToolArguments.TryRead(text, out var json, out var problem));
        Assert.Equal("", json);
        Assert.Contains(expected, problem, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void TheLongestTextIsMeasuredAsItWouldBeSent()
    {
        static string Of(int length) => "{\"a\":\"" + new string('x', length - 8) + "\"}";
        Assert.True(ToolArguments.TryRead(Of(ToolArguments.MaxChars), out var json, out _));
        Assert.Equal(ToolArguments.MaxChars, json.Length);
        Assert.False(ToolArguments.TryRead(Of(ToolArguments.MaxChars + 1), out _, out _));

        // Short as the model wrote it, and too long once its hidden characters are codes.
        Assert.False(ToolArguments.TryRead("{\"a\":\"" + new string('\u200b', 20_000) + "\"}", out _, out var problem));
        Assert.Contains("longer than 65536", problem, StringComparison.Ordinal);
    }
}
