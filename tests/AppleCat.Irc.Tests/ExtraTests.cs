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

using System.Collections.Immutable;
using AppleCat.Irc.Net;
using AppleCat.Irc.Session;

namespace AppleCat.Irc.Tests;

/// <summary>What a program needs to understand more of a server than the library does.</summary>
public sealed class ExtraTests
{
    [Fact]
    public void A_programs_own_tag_can_end_in_the_word_reply()
    {
        var t = Tester.Ready("message-tags");
        t.Server("@+example.org/reply=hello :ann!u@h TAGMSG me",
            "@+reply=m1;+draft/reply=m1;+typing=active;+draft/typing=active :ann!u@h TAGMSG me");
        var tag = t.One<ClientTagEvent>();
        Assert.Equal(("ann", "example.org/reply", "hello"), (tag.Conversation, tag.Name, tag.Value));
    }

    [Fact]
    public async Task Details_of_a_line_come_with_what_it_says()
    {
        await using var t = new Pretend();
        t.Network.Connect();
        var server = await t.Arrive();
        server.Send("@badges=vip/1;color=#ff0000 :ann!a@h PRIVMSG me :hi");
        var said = await t.Next<MessageEvent>();
        Assert.Equal("vip/1", said.Tags["badges"]);
        Assert.Equal("#ff0000", said.Tags["color"]);

        server.Send(":ann!a@h PRIVMSG me :plain");
        Assert.Empty((await t.Next<MessageEvent>()).Tags);
    }

    [Fact]
    public async Task A_line_can_be_taken_as_if_the_server_had_sent_it()
    {
        await using var t = new Pretend();
        await Assert.ThrowsAsync<NotConnectedException>(() => t.Network.SimulateAsync("PING x"));
        t.Network.Connect();
        var server = await t.Arrive();
        Assert.True(await t.Network.SimulateAsync(":ann!a@h PRIVMSG me :hi"));
        Assert.Equal("hi", (await t.Next<MessageEvent>()).Text);
        Assert.False(await t.Network.SimulateAsync(""));
        Assert.False(await t.Network.SimulateAsync("PING x\r\nPING y"));
        Assert.True(await t.Network.SimulateAsync("PING :there"));
        await server.Expect("PONG");
    }

    [Fact]
    public async Task An_unknown_command_is_told_whole()
    {
        await using var t = new Pretend();
        t.Network.Connect();
        var server = await t.Arrive();
        server.Send("@msg-id=raid :s USERNOTICE #a");
        var told = await t.Next<ServerReplyEvent>(e => e.Code == "USERNOTICE");
        Assert.Equal(["#a"], told.Parameters);
        Assert.Equal("raid", told.Tags["msg-id"]);
    }

    [Fact]
    public async Task Other_extensions_are_used_when_wanted()
    {
        await using var t = new Pretend(Pretend.Settings() with { WantsCapability = c => c is "example.org/tags" or "sts" or "tls" });
        t.Network.Connect();
        var server = await t.Accept();
        await server.Expect("USER");
        server.Send(":s CAP * LS :example.org/tags example.org/other tls");
        var asked = await server.Expect("CAP REQ");
        Assert.Contains("example.org/tags", asked, StringComparison.Ordinal);
        Assert.DoesNotContain("example.org/other", asked, StringComparison.Ordinal);
        Assert.DoesNotContain("tls", asked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_connection_gets_a_fresh_password()
    {
        var count = 0;
        await using var t = new Pretend(Pretend.Settings() with
        {
            ServerPassword = "old",
            FreshSecrets = _ => Task.FromResult<FreshSecrets?>(new FreshSecrets { ServerPassword = $"key{++count}" }),
        });
        t.Network.Connect();
        var first = await t.Accept();
        Assert.Equal("PASS key1", await first.Expect("PASS"));
        first.Hang();
        var second = await t.AcceptLater();
        Assert.Equal("PASS key2", await second.Expect("PASS"));
    }

    [Fact]
    public async Task Without_a_fresh_one_the_password_in_the_settings_goes()
    {
        await using var t = new Pretend(Pretend.Settings() with { ServerPassword = "old", FreshSecrets = _ => Task.FromResult<FreshSecrets?>(null) });
        t.Network.Connect();
        Assert.Equal("PASS old", await (await t.Accept()).Expect("PASS"));
    }

    [Fact]
    public async Task A_bouncer_never_gets_it()
    {
        await using var t = new Pretend(Pretend.Settings() with
        {
            Bouncer = new BouncerLogin { Kind = BouncerKind.Znc, User = "u", Password = "p" },
            FreshSecrets = _ => throw new InvalidOperationException("asked"),
        });
        t.Network.Connect();
        Assert.Equal("PASS u:p", await (await t.Accept()).Expect("PASS"));
    }

    [Fact]
    public async Task Trouble_with_it_is_tried_again_but_not_a_missing_sign_in()
    {
        var troubles = ImmutableQueue.Create<Exception>(new HttpRequestException("away"), new SignInNeededException("Sign in again"));
        await using var t = new Pretend(Pretend.Settings() with
        {
            FreshSecrets = _ =>
            {
                troubles = troubles.Dequeue(out var trouble);
                throw trouble;
            },
        });
        t.Network.Connect();
        var first = await t.Next<DisconnectedEvent>();
        Assert.Equal((DisconnectReason.Unreachable, "away"), (first.Reason, first.Detail));
        Assert.NotNull(first.RetryIn);
        t.Clock.Advance(TimeSpan.FromMinutes(10));
        var second = await t.Next<DisconnectedEvent>();
        Assert.Equal((DisconnectReason.LoginFailed, "Sign in again"), (second.Reason, second.Detail));
        Assert.Null(second.RetryIn);
    }
}
