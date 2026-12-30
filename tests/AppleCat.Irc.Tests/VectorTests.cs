// AppleCat.Irc, an IRC library for .NET
// Copyright (C) 2026 Jeremiah Ticket
//
// This program is free software: you can redistribute it and/or modify it under
// the terms of the GNU General Public License as published by the Free Software
// Foundation, either version 3 of the License, or (at your option) any later
// version.
//
// This program is distributed in the hope that it will be useful, but WITHOUT ANY
// WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A
// PARTICULAR PURPOSE. See the GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License along with
// this program. If not, see <https://www.gnu.org/licenses/>.
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using AppleCat.Irc.Protocol;
using YamlDotNet.Serialization;

namespace AppleCat.Irc.Tests;

/// <summary>The IRC community's own test data for parsers (ircdocs/parser-tests).</summary>
public sealed class VectorTests
{
    private static IEnumerable<Dictionary<object, object>> Load(string name)
    {
        var tests = (List<object>)new DeserializerBuilder().Build().Deserialize<Dictionary<string, object>>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Vectors", name + ".yaml")))["tests"];
        Assert.NotEmpty(tests);
        return tests.Cast<Dictionary<object, object>>();
    }

    private static string? Text(Dictionary<object, object> from, string key) => from.GetValueOrDefault(key) as string;

    private static List<string> List(Dictionary<object, object> from, string key) =>
        from.GetValueOrDefault(key) is List<object> list ? [.. list.Select(i => (string?)i ?? "")] : [];

    private static Dictionary<string, string> Tags(Dictionary<object, object> atoms) =>
        atoms.GetValueOrDefault("tags") is Dictionary<object, object> tags
            ? tags.ToDictionary(t => (string)t.Key, t => (string?)t.Value ?? "") : [];

    [Fact]
    public void Lines_are_split_as_expected()
    {
        foreach (var test in Load("msg-split"))
        {
            var input = Text(test, "input")!;
            var atoms = (Dictionary<object, object>)test["atoms"];
            Assert.True(IrcMessage.TryParse(input, out var message), input);
            Assert.Equal(Text(atoms, "verb"), message.Command);
            Assert.Equal(Text(atoms, "source"), message.Source?.ToString());
            Assert.Equal(List(atoms, "params"), message.Parameters);
            Assert.Equal(Tags(atoms).OrderBy(t => t.Key), message.Tags.OrderBy(t => t.Key));
        }
    }

    [Fact]
    public void Lines_are_built_as_expected()
    {
        var tested = 0;
        foreach (var test in Load("msg-join"))
        {
            var atoms = (Dictionary<object, object>)test["atoms"];
            if (Text(atoms, "source") is not null)
            {
                continue; // Programs never send one.
            }

            var message = Tags(atoms).Aggregate(
                new IrcMessage(Text(atoms, "verb")!, List(atoms, "params")), (m, t) => m.WithTag(t.Key, t.Value));
            Assert.Contains(message.ToLine(), List(test, "matches"));
            tested++;
        }

        Assert.True(tested > 3);
    }

    [Fact]
    public void Masks_match_as_expected()
    {
        foreach (var test in Load("mask-match"))
        {
            var mask = Text(test, "mask")!;
            Assert.All(List(test, "matches"), t => Assert.True(IrcMask.IsMatch(mask, t, CaseMapping.Ascii), $"{mask} {t}"));
            Assert.All(List(test, "fails"), t => Assert.False(IrcMask.IsMatch(mask, t, CaseMapping.Ascii), $"{mask} {t}"));
        }
    }

    [Fact]
    public void Sources_are_split_as_expected()
    {
        foreach (var test in Load("userhost-split"))
        {
            var atoms = (Dictionary<object, object>)test["atoms"];
            var source = IrcSource.Parse(Text(test, "source")!);
            Assert.Equal(Text(atoms, "nick") ?? "", source.Name);
            Assert.Equal(Text(atoms, "user") ?? "", source.User ?? "");
            Assert.Equal(Text(atoms, "host") ?? "", source.Host ?? "");
        }
    }
}
