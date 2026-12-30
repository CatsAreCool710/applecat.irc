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

/// <summary>Logging in when already on the server.</summary>
public class LaterLoginTests
{
    private static readonly LoginDetails Details = new() { Account = "acc", Password = "pw" };

    private static AnswerEffect Answer(Tester t) => Assert.Single(t.Others.OfType<AnswerEffect>());

    private static Tester Asked(string methods = "=PLAIN")
    {
        var t = Tester.Ready();
        t.Server($":s CAP me NEW :sasl{methods}");
        t.Clear();
        t.Do(t.Session.LogIn(Details).Effects);
        return t;
    }

    [Fact]
    public void Works_when_there_was_no_login_before()
    {
        var t = Asked();
        Assert.Equal(["CAP REQ sasl"], t.Sent);
        t.Server(":s CAP me ACK :sasl");
        Assert.Equal("AUTHENTICATE PLAIN", t.Sent[^1]);
        t.Server("AUTHENTICATE +", ":s 900 me me!u@h acc :Logged in", ":s 903 me :Done");
        Assert.Equal("acc", t.One<OwnAccountChangedEvent>().Account);
        Assert.Null(Answer(t).Code);

        // Again, to the same account, is told of too.
        t.Clear();
        t.Do(t.Session.LogIn(Details).Effects);
        Assert.Equal(["AUTHENTICATE PLAIN"], t.Sent);
        t.Server("AUTHENTICATE +", ":s 900 me me!u@h acc :Logged in", ":s 903 me :Done");
        t.One<OwnAccountChangedEvent>();

        // As are servers that don't name it.
        t.Clear();
        t.Do(t.Session.LogIn(Details).Effects);
        t.Server("AUTHENTICATE +", ":s 903 me :Done");
        t.One<OwnAccountChangedEvent>();
        t.Clear();
        t.Do(t.Session.LogIn(new LoginDetails { Account = "other", Password = "pw" }).Effects);
        t.Server("AUTHENTICATE +", ":s 903 me :Done");
        Assert.Equal("other", t.One<OwnAccountChangedEvent>().Account);
    }

    [Theory]
    [InlineData("alice", false)]
    [InlineData("ACC", true)]
    public void Already_logged_in_only_answers_a_request_for_the_same_account(string current, bool same)
    {
        var t = Tester.Ready();
        t.Server(":s CAP me NEW :sasl=PLAIN", $":s 900 me me!u@h {current} :Logged in");
        t.Clear();
        t.Do(t.Session.LogIn(Details).Effects);
        t.Server(":s CAP me ACK :sasl", ":s 907 me :Already");
        Assert.Equal(current, t.Session.Account);
        Assert.Equal(same ? null : "LOGIN_FAILED", Answer(t).Code);
        if (!same)
        {
            Assert.Equal(LoginFailure.Refused, t.One<LoginFailedEvent>().Failure);
            t.Clear();
            t.Server(":s 901 me me!u@h :Logged out", ":s CAP me DEL :sasl", ":s CAP me NEW :sasl=PLAIN");
            Assert.DoesNotContain("CAP REQ sasl", t.Sent);
        }
    }

    [Fact]
    public void An_unsuccessful_change_of_account_leaves_the_previous_choice()
    {
        var t = Asked();
        t.Server(":s CAP me ACK :sasl", ":s 900 me me!u@h acc :Logged in", ":s 903 me :Done");
        t.Clear();
        t.Do(t.Session.LogIn(new LoginDetails { Account = "other" }).Effects);
        Assert.Equal("LOGIN_FAILED", Answer(t).Code);
        t.Clear();
        t.Server(":s 901 me me!u@h :Logged out", ":s CAP me DEL :sasl", ":s CAP me NEW :sasl=PLAIN", ":s CAP me ACK :sasl");
        Assert.Contains("AUTHENTICATE PLAIN", t.Sent);
        t.Server(":s 903 me :Done");
        Assert.Equal("acc", t.Session.Account);
    }

    [Theory]
    [InlineData("906", true)]
    [InlineData("906", false)]
    [InlineData("904", true)]
    [InlineData("904", false)]
    public void A_reply_to_an_abandoned_login_only_ends_that_one(string code, bool before)
    {
        var t = Asked();
        t.Server(":s CAP me ACK :sasl", ":s 900 me me!u@h acc :Logged in", ":s 903 me :Done");
        t.Clear();
        t.Server(":s 901 me me!u@h :Logged out", ":s CAP me DEL :sasl", ":s CAP me NEW :sasl=PLAIN", ":s CAP me ACK :sasl");
        Assert.Contains("AUTHENTICATE PLAIN", t.Sent);
        t.Clock.Advance(TimeSpan.FromSeconds(61));
        t.Do(t.Session.Tick());
        Assert.Contains("AUTHENTICATE *", t.Sent);
        t.Clear();
        var reply = $":s {code} me :Stopped";
        if (before)
        {
            t.Server(reply);
        }

        t.Do(t.Session.LogIn(Details).Effects);
        if (!before)
        {
            t.Server(reply);
        }

        Assert.Empty(t.Others.OfType<AnswerEffect>());
        t.Server(":s 904 me :No");
        Assert.Equal("LOGIN_FAILED", Answer(t).Code);
        Assert.Equal(LoginFailure.Refused, t.One<LoginFailedEvent>().Failure);
    }

    [Fact]
    public void Says_when_it_is_refused_and_can_be_tried_again()
    {
        var t = Asked();
        t.Server(":s CAP me ACK :sasl", "AUTHENTICATE +", ":s 904 me :No");
        Assert.Equal(LoginFailure.Refused, t.One<LoginFailedEvent>().Failure);
        Assert.Equal("LOGIN_FAILED", Answer(t).Code);
        Assert.Empty(t.Others.OfType<EndEffect>());
        t.Clear();
        t.Do(t.Session.LogIn(Details).Effects);
        Assert.Equal(["AUTHENTICATE PLAIN"], t.Sent);
    }

    [Fact]
    public void Ends_when_the_server_will_not_or_does_not_answer()
    {
        var t = Asked();
        Assert.Equal("BUSY", Assert.Throws<RequestFailedException>(() => t.Session.LogIn(Details)).Code);
        t.Server(":s CAP me NAK :sasl");
        Assert.Equal("LOGIN_FAILED", Answer(t).Code);
        Assert.Equal("UNSUPPORTED", Assert.Throws<RequestFailedException>(() => t.Session.LogIn(Details)).Code);

        t = Asked();
        t.Clock.Advance(TimeSpan.FromMinutes(2));
        t.Do(t.Session.Tick());
        Assert.Equal("TIMEOUT", Answer(t).Code);

        t = Asked();
        t.Do(t.Session.ConnectionLost());
        Assert.Equal("DISCONNECTED", Answer(t).Code);
    }

    [Theory]
    [InlineData("empty", true)]
    [InlineData("table", true)]
    [InlineData("nothing", false)]
    [InlineData("refused", false)]
    [InlineData("short", false)]
    [InlineData("bad row", false)]
    [InlineData("other sender", false)]
    public void Checking_a_removal_needs_the_whole_list(string result, bool complete)
    {
        var t = Tester.Ready();
        t.Clear();
        t.Do(t.Session.ListZncNetworks(needsAnswer: true).Effects);
        const string From = ":*status!znc@znc.in PRIVMSG me :";
        const string Border = From + "+--------+--------+-------------------+--------+----------+";
        switch (result)
        {
            case "empty":
                t.Server(From + "No networks");
                break;
            case "refused":
                t.Server(From + "Request refused.");
                break;
            case "other sender":
                t.Server(":ann!u@h PRIVMSG me :No networks");
                break;
            case "table":
            case "short":
            case "bad row":
                t.Server(Border, From + "| Network | Im IRC | IRC-Server | IRC-Benutzer | Channels |", Border,
                    From + "| oftc | Nein |  |  |  |");
                if (result == "bad row")
                {
                    t.Server(From + "| libera | Yes |");
                }

                if (result != "short")
                {
                    t.Server(Border);
                }

                break;
        }

        t.Server(":irc.znc.in PONG irc.znc.in applecat-networks");
        var answer = Answer(t);
        Assert.Equal(complete ? null : "INCOMPLETE", answer.Code);
        if (result == "table")
        {
            Assert.Equal("oftc", Assert.Single(answer.Events.OfType<BouncerNetworkEvent>()).Network.Id);
        }
        else
        {
            Assert.Empty(answer.Events);
        }

        // A normal request still accepts an empty list.
        t.Clear();
        t.Do(t.Session.ListZncNetworks().Effects);
        t.Server(":irc.znc.in PONG irc.znc.in applecat-networks");
        Assert.Null(Answer(t).Code);
    }

    [Fact]
    public void Reads_the_networks_that_ZNC_has_in_any_language()
    {
        var t = Tester.Ready();
        t.Clear();
        t.Do(t.Session.ListZncNetworks().Effects);
        Assert.Equal(["ZNC *status ListNetworks", "PING applecat-networks"], t.Sent);
        Assert.Equal("BUSY", Assert.Throws<RequestFailedException>(() => t.Session.ListZncNetworks()).Code);
        const string From = ":*status!znc@znc.in PRIVMSG me :";
        t.Server(
            From + "+--------+--------+-------------------+--------+----------+",
            From + "| Network | Im IRC | IRC-Server | IRC-Benutzer | Channels |",
            From + "+--------+--------+-------------------+--------+----------+",
            From + "| libera | Ja | copper.libera.chat | me!u@h | 12 |",
            From + "| oftc | Nein |  |  |  |",
            From + "+--------+--------+-------------------+--------+----------+",
            From + "Something else",
            ":ann!u@h PRIVMSG me :| fake | Yes | s | m | 1 |",
            ":irc.znc.in PONG irc.znc.in applecat-networks");
        var answer = Answer(t);
        Assert.Null(answer.Code);
        Assert.Equal(["libera connected", "oftc disconnected"], answer.Events.OfType<BouncerNetworkEvent>().Select(e => $"{e.Network.Id} {e.Network.State}"));
        Assert.Equal(["Something else", "| fake | Yes | s | m | 1 |"], t.Events.OfType<MessageEvent>().Select(m => m.Text));

        // Not asked for, a table is only something that ZNC says.
        t.Clear();
        t.Server(From + "| libera | Yes | copper.libera.chat | me!u@h | 12 |");
        t.One<MessageEvent>();

        t.Do(t.Session.ListZncNetworks().Effects);
        t.Clock.Advance(TimeSpan.FromMinutes(2));
        t.Do(t.Session.Tick());
        Assert.Equal("TIMEOUT", Answer(t).Code);
    }
}
