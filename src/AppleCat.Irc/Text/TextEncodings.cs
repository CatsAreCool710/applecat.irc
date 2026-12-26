using System.Text;

namespace AppleCat.Irc.Text;

/// <summary>Turns lines into text. IRC never says which encoding a line is in.</summary>
public static class TextEncodings
{
    private static readonly UTF8Encoding PlainUtf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>UTF-8, without a mark at the start.</summary>
    public static Encoding Utf8 => PlainUtf8;

    /// <summary>What a line that isn't UTF-8 is most likely in.</summary>
    public static Encoding Western => Get("windows-1252");

    /// <summary>An encoding by name, such as <c>windows-1251</c> or <c>koi8-r</c>. Throws when there is none.</summary>
    public static Encoding Get(string name) =>
        CodePagesEncodingProvider.Instance.GetEncoding(name) ?? Encoding.GetEncoding(name);

    /// <summary>Reads a line as UTF-8 if it is valid, and otherwise in the fallback.</summary>
    public static string Decode(ReadOnlySpan<byte> line, Encoding fallback)
    {
        ArgumentNullException.ThrowIfNull(fallback);
        return (System.Text.Unicode.Utf8.IsValid(line) ? PlainUtf8 : fallback).GetString(line);
    }
}
