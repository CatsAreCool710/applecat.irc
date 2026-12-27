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

using System.Diagnostics;
using System.Text;
using AppleCat.Irc.Protocol;
using AppleCat.Irc.Session;
using AppleCat.Irc.Text;

namespace AppleCat.Irc.Tests;

/// <summary>What leaves is one line and what was shown, and what was lost isn't taken for sent.</summary>
public sealed class WholeLineTests
{
    [Theory]
    [InlineData("koi8-r")]
    [InlineData("koi8-u")]
    [InlineData("cp866")]
    [InlineData("ibm437")]
    [InlineData("ibm850")]
    [InlineData("ibm852")]
    [InlineData("windows-874")]
    [InlineData("windows-1252")]
    [InlineData("shift_jis")]
    public void No_symbol_ends_a_line_in_an_old_encoding(string name)
    {
        var encoding = TextEncodings.Get(name);
        for (var c = 0x20; c < 0xFFFF; c++)
        {
            if (char.IsSurrogate((char)c))
            {
                continue;
            }

            Assert.DoesNotContain(encoding.GetBytes([(char)c]), b => b is 0 or 10 or 13);
        }
    }

    [Fact]
    public async Task A_symbol_never_makes_a_command_of_its_own()
    {
        // Such an encoding can also come from elsewhere, with what .NET does by itself.
        var koi = CodePagesEncodingProvider.Instance.GetEncoding("koi8-r")!;
        await using var p = new Pretend(Pretend.Settings() with { SendEncoding = koi });
        p.Network.Connect();
        var server = await p.Arrive();
        await p.Network.SendAsync(new IrcMessage("PRIVMSG", "#a", "one\u25D9QUIT"));
        Assert.Equal("PRIVMSG #a one?QUIT", await server.Expect("PRIVMSG"));
        await p.Network.SayAsync("#a", "two\u25D9QUIT");
        Assert.Equal("PRIVMSG #a two", await server.Expect(""));
        Assert.Equal("PRIVMSG #a QUIT", await server.Expect(""));
    }

    [Fact]
    public void A_line_made_to_take_long_does_not()
    {
        var watch = Stopwatch.StartNew();
        LineRedactor.Redact("MODE #a " + string.Concat(Enumerable.Repeat("+" + new string('k', 60) + "! ", 130)));
        LineRedactor.Redact(string.Concat(Enumerable.Repeat("BOUNCER ", 1000)));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), watch.Elapsed.ToString());
        Assert.Equal("BOUNCER ADDNETWORK host=a;pass=[hidden];name=b", LineRedactor.Redact("BOUNCER ADDNETWORK host=a;pass=hunter2;name=b"));
        Assert.DoesNotContain("hunter2", LineRedactor.Redact("AUTHSERV AUTH ann hunter2"), StringComparison.Ordinal);
    }

    [Fact]
    public void What_a_dead_connection_took_may_not_have_been_sent()
    {
        var t = Tester.Ready();
        var arrived = t.Say("#a", "one")[0];
        t.Clock.Advance(TimeSpan.FromSeconds(5));
        t.Server(":ann!u@h PRIVMSG #a :hi");
        var lost = t.Say("#a", "two")[0];

        // Nothing more is heard, however long it takes to notice.
        t.Clock.Advance(TimeSpan.FromSeconds(90));
        t.Do(t.Session.Tick());
        t.Do(t.Session.ConnectionLost());
        var failed = t.One<SendFailedEvent>();
        Assert.Equal((lost, true), (failed.SendId, failed.MayHaveArrived));
        Assert.NotEqual(arrived, failed.SendId);
    }

    [Fact]
    public void What_was_said_before_leaving_has_been_sent()
    {
        var t = Tester.Ready();
        t.Say("#a", "bye");
        t.Do(t.Session.ConnectionLost(isWanted: true));
        Assert.Empty(t.Events.OfType<SendFailedEvent>());
    }

    [Fact]
    public void An_old_message_is_not_blamed_for_a_later_mistake()
    {
        var t = Tester.Ready();
        t.Say("ann", "hello");
        t.Clock.Advance(TimeSpan.FromSeconds(20));
        t.Server(":s 401 me ann :No such nick");
        Assert.Empty(t.Events.OfType<SendFailedEvent>());
    }

    [Fact]
    public void Names_are_asked_for_again_after_a_bouncer_is_back()
    {
        var t = Tester.Ready("soju.im/no-implicit-names");
        t.Server(":me!user@host JOIN #a");
        t.Clear();
        t.Server(":me!user@host JOIN #a");
        Assert.Contains("NAMES #a", t.Sent);
    }

    [Fact]
    public void One_end_can_be_for_several_people()
    {
        var t = Tester.Ready();
        t.Server(":s 311 me ann u h * :Ann", ":s 311 me bob u h * :Bob", ":s 318 me ann,bob :End");
        Assert.Equal(["ann", "bob"], t.Events.OfType<WhoisEvent>().Select(w => w.User.Nick));
    }
}
