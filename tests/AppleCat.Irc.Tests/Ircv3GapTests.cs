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

using AppleCat.Irc.Net;
using AppleCat.Irc.Session;
using Xunit;

namespace AppleCat.Irc.Tests;

/// <summary>Smaller extensions, and what soju's own service says.</summary>
public sealed class Ircv3GapTests
{
    [Theory]
    [InlineData("soju.im/no-implicit-names draft/no-implicit-names", "draft/no-implicit-names")]
    [InlineData("soju.im/no-implicit-names", "soju.im/no-implicit-names")]
    public void Asks_who_is_in_a_channel_when_the_server_does_not_say(string offered, string asked)
    {
        var t = new Tester();
        t.Server($":s CAP * LS :{offered}");
        Assert.Contains(t.Sent, l => l.StartsWith("CAP REQ", StringComparison.Ordinal) && l.EndsWith(asked, StringComparison.Ordinal));
        t.Server($":s CAP * ACK :{asked}", ":s 001 me :Hi", ":s 376 me :End").Clear();
        t.Server(":me!u@h JOIN #a");
        Assert.Contains("NAMES #a", t.Sent);
        Assert.DoesNotContain(Tester.Ready().Server(":me!u@h JOIN #a").Sent, l => l.StartsWith("NAMES", StringComparison.Ordinal));
    }

    [Fact]
    public void Learns_the_rules_before_it_is_let_in()
    {
        var t = new Tester();
        t.Server(":s CAP * LS :draft/extended-isupport batch", ":s CAP * ACK :draft/extended-isupport batch");
        Assert.Contains("ISUPPORT", t.Sent);
        t.Server(":s BATCH +1 draft/isupport", "@batch=1 :s 005 * NETWORK=Cats CHANTYPES=#! :are supported", ":s BATCH -1");
        Assert.Equal("Cats", t.Session.Rules.NetworkName);
        Assert.True(t.Session.Rules.IsChannel("!a"));
    }

    [Fact]
    public void Knows_who_the_server_says_runs_it()
    {
        var t = Tester.Ready("message-tags");
        t.Server("@draft/oper :ann!u@h PRIVMSG me :hi", ":bob!u@h PRIVMSG me :hi");
        Assert.Equal([true, false], t.Events.OfType<MessageEvent>().Select(m => m.IsFromServerOperator));
    }

    [Fact]
    public void Takes_a_reaction_back_once_however_it_is_said()
    {
        var t = Tester.Ready("message-tags echo-message");
        t.Server("@+draft/reply=1;+draft/unreact=x;+draft/react-removed=x :ann!u@h TAGMSG me", "@+draft/reply=1;+draft/react-removed=y :ann!u@h TAGMSG me");
        Assert.Equal([("x", false), ("y", false)], t.Events.OfType<ReactionEvent>().Select(r => (r.Reaction, r.IsAdded)));
    }

    [Fact]
    public async Task What_comes_along_with_history_is_no_part_of_it()
    {
        var token = TestContext.Current.CancellationToken;
        await using var p = new Pretend(Pretend.Settings());
        p.Network.Connect();
        var server = await p.Arrive("batch message-tags server-time draft/chathistory");
        var asked = p.Network.GetHistoryAsync("ann", limit: 10);
        await server.Expect("CHATHISTORY");
        server.Send(":s BATCH +1 chathistory ann",
            "@batch=1;msgid=0;draft/chathistory-context;time=2026-01-01T00:00:00.000Z :ann!u@h PRIVMSG me :long ago",
            "@batch=1;msgid=5;time=2026-12-25T00:00:00.000Z :ann!u@h PRIVMSG me :now",
            "@batch=1;+draft/reply=5;+draft/react=x;draft/chathistory-context;time=2026-12-25T00:01:00.000Z :ann!u@h TAGMSG me",
            ":s BATCH -1");
        var page = await asked.WaitAsync(TimeSpan.FromSeconds(10), token);
        Assert.False(page.IsEnd);
        Assert.Equal("now", Assert.Single(page.Events.OfType<MessageEvent>()).Text);
        Assert.Single(page.Events.OfType<ReactionEvent>());

        asked = p.Network.GetHistoryAsync("ann", limit: 10);
        await server.Expect("CHATHISTORY");
        server.Send(":s BATCH +2 chathistory ann", "@batch=2;draft/chathistory-context :ann!u@h PRIVMSG me :extra", ":s BATCH -2");
        Assert.True((await asked.WaitAsync(TimeSpan.FromSeconds(10), token)).IsEnd);
    }

    [Fact]
    public async Task Finds_out_which_networks_of_soju_are_off()
    {
        await using var p = new Pretend(Pretend.Settings());
        p.Network.Connect();
        var server = await p.Arrive("batch soju.im/bouncer-networks echo-message");
        var asked = p.Network.ListSojuStatusAsync();
        await server.Expect("PRIVMSG BouncerServ");
        var mark = (await server.Expect("PING"))[5..];
        server.Send(":me!u@h PRIVMSG BouncerServ :network status",
            ":BouncerServ!b@b PRIVMSG me :libera [connected as me_, current]: 12 channels",
            ":BouncerServ!b@b PRIVMSG me :My net (irc.example.org) [disabled]",
            ":BouncerServ!b@b PRIVMSG me :oftc [disconnected]: dial tcp: timeout",
            $":s PONG s {mark}");
        var networks = await asked.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal([("libera", "connected"), ("My net", "disabled"), ("oftc", "disconnected")], networks.Select(n => (n.Name, n.State)));
    }

    [Fact]
    public void Logs_in_to_soju_with_a_certificate()
    {
        var login = new BouncerLogin { Kind = BouncerKind.Soju, User = "ann", Password = "pw", UseClientCertificate = true }.Login!;
        Assert.True(login.UseClientCertificate);
        Assert.Null(login.Password);
    }
}
