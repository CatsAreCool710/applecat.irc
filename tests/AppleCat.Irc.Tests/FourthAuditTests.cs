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

using AppleCat.Irc.Session;

namespace AppleCat.Irc.Tests;

/// <summary>What the audit of December 28, 2026 found.</summary>
public sealed class FourthAuditTests
{
    private static CancellationToken Stop => TestContext.Current.CancellationToken;

    // ---- Channels that need an account.

    [Theory]
    [InlineData("forget")]
    [InlineData("part")]
    [InlineData("part before the refusal")]
    [InlineData("join")]
    public async Task A_channel_that_is_not_wanted_any_more_is_not_joined_after_logging_in(string how)
    {
        await using var p = new Pretend(Pretend.Settings("#Cats[1]", "#dogs"));
        p.Network.Connect();
        var server = await p.Arrive();
        await server.Expect("JOIN");
        if (how == "part before the refusal")
        {
            await p.Network.PartAsync("#cats{1}");
        }

        server.Send(":s 477 me #Cats[1] :Log in", ":s 477 me #dogs :Log in");
        await p.Next<JoinFailedEvent>(e => e.Channel == "#dogs");
        switch (how)
        {
            case "forget":
                p.Network.Forget("#cats{1}");
                break;
            case "part":
                await p.Network.PartAsync("#cats{1}");
                break;
            case "join":
                server.Send(":me!u@h JOIN #cats{1}");
                await p.Next<JoinedEvent>();
                break;
        }

        await p.Settle();
        server.Send(":s 900 me me!u@h acc :In");
        Assert.Equal("JOIN #dogs", await server.Expect("JOIN"));
    }

    // ---- Nicks.

    [Fact]
    public void Each_nick_asked_for_has_an_answer_of_its_own()
    {
        var t = Tester.Ready();
        t.Do(t.Session.ChangeNick("Ann"));
        t.Do(t.Session.ChangeNick("Bob"));
        t.Server(":s 433 me Ann :in use");
        Assert.Equal("Ann", t.One<NickRefusedEvent>().Nick);
        t.Server(":me!u@h NICK Bob");
        Assert.Equal(("Bob", "Bob"), (t.Session.Nick, t.Session.GrantedNick));

        // The other way around: the first works, and the second doesn't.
        t.Clear();
        t.Do(t.Session.ChangeNick("Cat"));
        t.Do(t.Session.ChangeNick("Dan"));
        t.Server(":Bob!u@h NICK Cat", ":s 433 Cat Dan :in use");
        Assert.Equal("Dan", t.One<NickRefusedEvent>().Nick);
        t.Clear();

        // Cat is the one to keep, so nobody tries for another one.
        t.Server(":Cat!u@h JOIN #a", ":Dan!x@y JOIN #a", ":Dan!x@y QUIT :bye", ":Bob!x@y JOIN #a", ":Bob!x@y QUIT :bye");
        Assert.Empty(t.Sent);

        // An old answer is about none of them.
        t.Server(":s 433 Cat Dan :in use");
        Assert.Empty(t.Events.OfType<NickRefusedEvent>());
    }

    [Fact]
    public void Refusals_without_a_nick_come_in_order()
    {
        var t = Tester.Ready();
        t.Do(t.Session.ChangeNick("Ann"));
        t.Do(t.Session.ChangeNick("Bob"));
        t.Server(":s 447 me :Not while on #a", ":s 438 me :Too fast");
        Assert.Equal(["Ann", "Bob"], t.Events.OfType<NickRefusedEvent>().Select(e => e.Nick));

        // However many are asked for, only the last few are remembered.
        for (var i = 0; i < 1000; i++)
        {
            t.Do(t.Session.ChangeNick("n" + i));
        }

        t.Clear();
        t.Server([.. Enumerable.Repeat(":s 438 me :Too fast", 1000)]);
        Assert.InRange(t.Events.OfType<NickRefusedEvent>().Count(), 1, 20);
    }

    [Fact]
    public async Task Comes_back_with_the_nick_that_was_given_before_one_was_refused()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive();
        await p.Network.ChangeNickAsync("Ann");
        await p.Network.ChangeNickAsync("Bob");
        server.Send(":me!u@h NICK Ann", ":s 433 Ann Bob :in use");
        Assert.Equal("Bob", (await p.Next<NickRefusedEvent>()).Nick);
        server.Hang();
        Assert.Equal("NICK Ann", await (await p.AcceptLater()).Expect("NICK"));
    }
}
