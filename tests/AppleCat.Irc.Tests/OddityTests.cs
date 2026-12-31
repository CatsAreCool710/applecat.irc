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

using System.Security.Cryptography;
using System.Text;
using AppleCat.Irc.Net;
using AppleCat.Irc.Protocol;
using AppleCat.Irc.Session;
using AppleCat.Irc.Text;

namespace AppleCat.Irc.Tests;

/// <summary>Odd servers, wrong clocks, and connections that come and go at bad moments.</summary>
public sealed class OddityTests
{
    private const string Bold = "\x02";

    // ---- Time.

    [Fact]
    public void One_line_from_the_future_or_a_changed_clock_makes_nothing_old()
    {
        var clock = new WrongClock();
        var t = Tester.For(new IrcSession(new SessionOptions { Nick = "me", Clock = clock }));
        t.Server(":s CAP * LS :server-time", ":s CAP * ACK :server-time", ":s 001 me :Hi", ":me!u@h JOIN #a", "@time=2027-12-26T12:00:00.000Z :ann!u@h PRIVMSG #a :future");
        t.Server("@time=2026-12-26T12:00:00.000Z :s PONG s :x", "@time=2026-12-26T12:00:01.000Z :ann!u@h PRIVMSG #a :now");
        Assert.False(t.Events.OfType<MessageEvent>().Last().IsHistory);

        // Ours was two hours behind, and is put right.
        clock.Difference = TimeSpan.FromHours(2);
        t.Server("@time=2026-12-26T12:00:02.000Z :ann!u@h PRIVMSG #a :still now");
        Assert.False(t.Events.OfType<MessageEvent>().Last().IsHistory);
        t.Server("@time=2026-12-26T11:00:00.000Z :ann!u@h PRIVMSG #a :an hour ago");
        Assert.True(t.Events.OfType<MessageEvent>().Last().IsHistory);
    }

    /// <summary>A clock that somebody sets, while time itself goes on as before.</summary>
    private sealed class WrongClock : TimeProvider
    {
        public TimeSpan Difference { get; set; }

        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero) + Difference;
    }

    // ---- What people say.

    [Fact]
    public void Text_cut_inside_a_character_is_still_read_as_utf8()
    {
        var whole = Encoding.UTF8.GetBytes("grüße an alle 🐱");
        Assert.Equal("grüße an alle ", TextEncodings.Decode(whole.AsSpan(0, whole.Length - 1), TextEncodings.Western));
        Assert.Equal("café", TextEncodings.Decode([.. "caf"u8, 0xE9], TextEncodings.Western));
        Assert.Equal("müde é", TextEncodings.Decode([(byte)'m', 0xFC, .. "de "u8, 0xE9], TextEncodings.Western));
    }

    [Fact]
    public void Long_bold_text_sent_together_has_no_second_mark()
    {
        var t = Tester.Ready("batch message-tags");
        t.Server(":me!u@h JOIN #a", ":s CAP * NEW :draft/multiline=max-bytes=4096,max-lines=20", ":s CAP * ACK :draft/multiline");
        t.Clear();
        var text = Bold + string.Join(' ', Enumerable.Repeat("word", 200));
        t.Say("#a", text);
        var lines = t.Sent.Where(l => l.Contains("PRIVMSG", StringComparison.Ordinal)).ToList();
        Assert.True(lines.Count > 1);
        Assert.Equal(1, lines.Sum(l => l.Count(c => c == Bold[0])));
    }

    [Fact]
    public void Nothing_at_all_is_not_a_message()
    {
        var t = Tester.Ready();
        t.Server(":me!u@h JOIN #a", ":ann!u@h PRIVMSG #a : ", ":ann!u@h PRIVMSG #a :\u0001ACTION \u0001");
        Assert.Empty(t.Events.OfType<MessageEvent>());
    }

    [Fact]
    public void A_greeting_before_the_server_gives_its_name_is_no_private_chat()
    {
        var t = new Tester();
        t.Server(":myhost NOTICE * :Looking up", ":ann!user@host NOTICE me :hello");
        Assert.Equal([null, "ann"], t.Events.OfType<MessageEvent>().Select(m => m.Conversation));
    }

    [Fact]
    public void A_server_without_a_dot_in_its_name_is_no_person()
    {
        var t = new Tester();
        t.Server(":localhost 001 me :Hi", ":localhost 376 me :End", ":localhost NOTICE me :Welcome", ":ann!u@h NOTICE me :hi");
        Assert.Equal([null, "ann"], t.Events.OfType<MessageEvent>().Select(m => m.Conversation));
    }

    [Fact]
    public void A_refusal_is_about_the_message_just_sent()
    {
        var t = Tester.Ready();
        t.Server(":me!u@h JOIN #a");
        var first = Assert.Single(t.Say("#a", "one"));
        t.Clock.Advance(TimeSpan.FromSeconds(30));
        var second = Assert.Single(t.Say("#a", "two"));
        t.Server(":s 404 me #a :No");
        Assert.Equal(second, t.One<SendFailedEvent>().SendId);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void Ignored_people_get_no_answers_to_their_programs()
    {
        var t = Tester.For(new IrcSession(new SessionOptions { Nick = "me", CtcpReply = q => CtcpReplies.Answer(q, ["PING", "VERSION"], n => n switch { "PING" => CtcpReplies.Asked, "VERSION" => "Test", _ => null }), MayAnswer = s => s.Name != "eve" }));
        t.Server(":s 001 me :Hi", ":eve!u@h PRIVMSG me :\u0001VERSION\u0001", ":ann!u@h PRIVMSG me :\u0001VERSION\u0001");
        Assert.Equal("NOTICE ann :\u0001VERSION Test\u0001", Assert.Single(t.Sent, l => l.StartsWith("NOTICE", StringComparison.Ordinal)));
    }

    // ---- Nicks, accounts and who is there.

    [Fact]
    public void Does_not_fight_for_a_nick_that_services_took()
    {
        var t = Tester.Ready("", "MONITOR=100");
        t.Server(":me!u@h NICK Guest123");
        t.Clock.Advance(TimeSpan.FromMinutes(2));
        t.Do(t.Session.Tick());
        t.Server(":s 731 Guest123 :me");
        Assert.DoesNotContain(t.Sent, l => l.StartsWith("NICK", StringComparison.Ordinal) || l.StartsWith("MONITOR +", StringComparison.Ordinal));
    }

    [Fact]
    public void Logging_in_on_ircu_is_no_leaving()
    {
        var t = Tester.Ready();
        t.Server(":me!u@h JOIN #a", ":me!u@h JOIN #b", ":ann!u@h JOIN #a", ":ann!u@h JOIN #b", ":bob!u@h JOIN #a");
        t.Clear();
        t.Server(":ann!u@h QUIT :Registered", ":ann!u@ann.users.undernet.org JOIN #a", ":ann!u@ann.users.undernet.org JOIN #b", ":bob!u@h QUIT :Registered");
        var change = Assert.IsType<UserChangedEvent>(Assert.Single(t.Events));
        Assert.Equal(("h", "ann.users.undernet.org"), (change.Before.Host, change.After.Host));
        Assert.Equal(2, t.Session.Snapshot("#a")!.Members.Length);
        t.Clock.Advance(TimeSpan.FromSeconds(6));
        t.Do(t.Session.Tick());
        Assert.Equal("bob", t.One<QuitEvent>().User.Nick);
    }

    [Fact]
    public void Answers_to_the_users_own_question_are_shown()
    {
        var t = Tester.Ready();
        t.Do(t.Session.WatchFor(["ann"]));
        t.Server(":s 303 me :zed", ":s 303 me :ann");
        Assert.Equal("303", t.One<ServerReplyEvent>().Code);
        Assert.True(t.One<PresenceEvent>().IsOnline);
    }

    [Fact]
    public void Watches_for_everyone_where_the_server_gives_no_limit()
    {
        var t = Tester.Ready("", "MONITOR");
        t.Do(t.Session.WatchFor([.. Enumerable.Range(0, 150).Select(i => $"n{i}")]));
        Assert.Equal(150, t.Sent.Sum(l => l[l.LastIndexOf(' ')..].Split(',').Length));
    }

    [Theory]
    [InlineData("SCRAM-SHA-256,PLAIN", true)]
    [InlineData("SCRAM-SHA-256", false)]
    public void An_account_from_before_scram_can_still_log_in(string methods, bool isTriedAgain)
    {
        var t = new Tester(new LoginDetails { Account = "acc", Password = "pw" });
        t.Server($":s CAP * LS :sasl={methods}", ":s CAP * ACK :sasl", ":s 904 me :No");
        Assert.Equal(isTriedAgain, t.Sent.Contains("AUTHENTICATE PLAIN"));
        Assert.Equal(!isTriedAgain, t.Events.OfType<LoginFailedEvent>().Any());
    }

    [Theory]
    [InlineData("=SCRAM-SHA-256,PLAIN", null, "SCRAM-SHA-256")]
    [InlineData("=SCRAM-SHA-512,SCRAM-SHA-256,PLAIN", null, "SCRAM-SHA-512")]
    [InlineData("", null, "SCRAM-SHA-256")]
    [InlineData("=PLAIN", null, null)]
    [InlineData("=SCRAM-SHA-256", null, null)]
    [InlineData("=SCRAM-SHA-256,PLAIN", "SCRAM-SHA-256", null)]
    public void Tells_when_the_password_itself_is_sent_after_all(string methods, string? only, string? refused)
    {
        var t = new Tester(new LoginDetails { Account = "acc", Password = "pw", Method = only });
        t.Server($":s CAP * LS :sasl{methods}", ":s CAP * ACK :sasl", ":s 904 me :No");
        Assert.Equal(refused, t.Events.OfType<LoginFellBackEvent>().SingleOrDefault()?.Refused);
        Assert.Equal(refused is not null || methods == "=PLAIN", t.Sent.Contains("AUTHENTICATE PLAIN"));
    }

    private static Tester Known(string method, LoginDetails login) => Tester.For(new IrcSession(new SessionOptions
    {
        Nick = "me",
        Login = login,
        KnownLoginMethod = method,
        IsSecure = true,
        IsPrivate = true,
    }));

    [Theory]
    [InlineData("SCRAM-SHA-256,PLAIN", ":s 904 me :No")]
    [InlineData("SCRAM-SHA-512,PLAIN", ":s 904 me :No")]
    [InlineData("PLAIN")]
    [InlineData("plain,EXTERNAL")]
    [InlineData("", ":s 904 me :No")]
    [InlineData("SCRAM-SHA-256", ":s 908 me PLAIN :are available", ":s 904 me :No")]
    public void A_server_that_took_the_better_way_does_not_get_the_password_itself(string methods, params string[] answers)
    {
        foreach (var device in new[] { null, "pc" })
        {
            var t = Known("SCRAM-SHA-256", new LoginDetails { Account = "acc", Password = "pw", Device = device });
            t.Server($":s CAP * LS :draft/persistence sasl{(methods.Length > 0 ? "=" : "")}{methods}", ":s CAP * ACK :draft/persistence sasl");
            t.Server(answers);
            Assert.DoesNotContain("AUTHENTICATE PLAIN", t.Sent);
            var failed = t.One<LoginFailedEvent>();
            Assert.Equal((LoginFailure.NotSafe, "SCRAM-SHA-256"), (failed.Failure, failed.KnownMethod));
            Assert.Equal(SessionEnd.LoginFailed, Assert.Single(t.Others.OfType<EndEffect>()).Reason);
        }
    }

    [Theory]
    [InlineData("SCRAM-SHA-256", "PLAIN", "SCRAM-SHA-256,PLAIN")]
    [InlineData("SCRAM-SHA-256", "PLAIN", "PLAIN")]
    [InlineData("PLAIN", null, "PLAIN")]
    [InlineData("EXTERNAL", null, "PLAIN")]
    public void The_password_itself_is_sent_where_that_was_chosen_or_always_so(string known, string? chosen, string methods)
    {
        var t = Known(known, new LoginDetails { Account = "acc", Password = "pw", Method = chosen });
        t.Server($":s CAP * LS :sasl={methods}", ":s CAP * ACK :sasl");
        Assert.Equal("AUTHENTICATE PLAIN", t.Sent[^1]);
    }

    [Fact]
    public void Another_account_is_not_held_to_how_the_first_one_logged_in()
    {
        var t = Known("SCRAM-SHA-256", new LoginDetails { Account = "acc", Password = "pw", IsOptional = true });
        t.Server(":s CAP * LS :sasl=PLAIN", ":s CAP * ACK :sasl", ":s 001 me :Hi", ":s 376 me :End");
        Assert.DoesNotContain("AUTHENTICATE PLAIN", t.Sent);
        t.Clear();
        t.Do(t.Session.LogIn(new LoginDetails { Account = "ACC", Password = "pw" }).Effects);
        Assert.DoesNotContain("AUTHENTICATE PLAIN", t.Sent);
        t.Do(t.Session.LogIn(new LoginDetails { Account = "other", Password = "pw" }).Effects);
        Assert.Equal("AUTHENTICATE PLAIN", t.Sent[^1]);
        t.Server("AUTHENTICATE +", ":s 903 me :Done");
        Assert.Equal(new LoginSucceededEvent("other", "PLAIN").Method, t.One<LoginSucceededEvent>().Method);
    }

    [Fact]
    public void A_login_that_worked_counts_for_the_rest_of_the_connection()
    {
        // The example of RFC 7677 has another nonce, so the server's side is worked out here.
        var t = new Tester(new LoginDetails { Account = "acc", Password = "pw" });
        t.Server(":s CAP * LS :cap-notify sasl=SCRAM-SHA-256,PLAIN", ":s CAP * ACK :cap-notify sasl", "AUTHENTICATE +");
        var first = Encoding.UTF8.GetString(Convert.FromBase64String(t.Sent[^1]["AUTHENTICATE ".Length..]))["n,,".Length..];
        var salt = new byte[16];
        var challenge = $"r={first[(first.IndexOf(",r=", StringComparison.Ordinal) + 3)..]}more,s={Convert.ToBase64String(salt)},i=4096";
        t.Server("AUTHENTICATE " + Convert.ToBase64String(Encoding.UTF8.GetBytes(challenge)));
        var answer = Encoding.UTF8.GetString(Convert.FromBase64String(t.Sent[^1]["AUTHENTICATE ".Length..]));
        var key = HMACSHA256.HashData(Rfc2898DeriveBytes.Pbkdf2("pw", salt, 4096, HashAlgorithmName.SHA256, 32), "Server Key"u8);
        var proof = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{first},{challenge},{answer[..answer.IndexOf(",p=", StringComparison.Ordinal)]}"));
        t.Server("AUTHENTICATE " + Convert.ToBase64String(Encoding.UTF8.GetBytes("v=" + Convert.ToBase64String(proof))), ":s 900 me me!u@h acc :In", ":s 903 me :Done", ":s 001 me :Hi", ":s 376 me :End");
        var worked = t.One<LoginSucceededEvent>();
        Assert.Equal(("acc", "SCRAM-SHA-256"), (worked.Account, worked.Method));

        // The services went away and came back with less.
        t.Server(":s 901 me me!u@h :Out", ":s CAP me DEL :sasl");
        t.Clear();
        t.Server(":s CAP me NEW :sasl=PLAIN", ":s CAP me ACK :sasl");
        Assert.DoesNotContain("AUTHENTICATE PLAIN", t.Sent);
        Assert.Equal(LoginFailure.NotSafe, t.One<LoginFailedEvent>().Failure);
    }

    // ---- The connection.

    private static NetworkSettings WithLogin => new()
    {
        Host = "irc.test",
        Nick = "me",
        Channels = [new ChannelToJoin("#a")],
        CommandsOnConnect = ["PRIVMSG NickServ :IDENTIFY secret"],
    };

    [Theory]
    [InlineData(":me MODE me :+r")]
    [InlineData(":s 900 me me!u@h acc :Logged in")]
    [InlineData(":NickServ!s@s NOTICE me :Password accepted")]
    [InlineData(null)]
    public async Task Joins_once_logged_in(string? sign)
    {
        await using var p = new Pretend(WithLogin);
        p.Network.Connect();
        var server = await p.Arrive();
        await server.Expect("PRIVMSG NickServ");
        server.Send(":NickServ!s@s NOTICE me :This nick is registered. Identify first");
        await p.Next<MessageEvent>();
        await p.Settle();
        Assert.DoesNotContain(server.Received(), l => l.StartsWith("JOIN", StringComparison.Ordinal));
        if (sign is null)
        {
            await p.Pass(12);
        }
        else
        {
            server.Send(sign);
        }

        Assert.Equal("JOIN #a", await server.Expect("JOIN"));
    }

    [Fact]
    public async Task Notices_quickly_that_the_connection_died_in_its_sleep()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive();
        await p.Pass(61);
        await server.Expect("PING");
        p.Network.CheckNow();
        await server.Expect("PING");
        await p.Pass(12);
        Assert.Equal(DisconnectReason.TimedOut, (await p.Next<DisconnectedEvent>()).Reason);
    }

    [Fact]
    public async Task Tells_only_the_newest_read_position_even_from_while_away()
    {
        await using var p = new Pretend();
        var start = p.Clock.GetUtcNow();
        p.Network.MarkRead("#a", start);
        p.Network.Connect();
        var server = await p.Accept();
        await server.Expect("USER");
        server.Send(":s CAP * LS :draft/read-marker", ":s CAP * ACK :draft/read-marker", ":s 001 me :Hi", ":s 376 me :End");
        Assert.EndsWith("12:00:00.000Z", await server.Expect("MARKREAD #a"));
        for (var i = 1; i <= 3; i++)
        {
            p.Network.MarkRead("#a", start.AddSeconds(i));
        }

        p.Network.MarkRead("#a", start);
        await p.Pass(6);
        Assert.EndsWith("12:00:03.000Z", await server.Expect("MARKREAD #a"));
        await p.Pass(6);
        Assert.DoesNotContain(server.Received(), l => l.StartsWith("MARKREAD", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_channel_left_while_away_is_not_joined_again()
    {
        await using var p = new Pretend(Pretend.Settings("#a", "#b"));
        p.Network.Connect();
        var server = await p.Arrive();
        await server.Expect("JOIN");
        server.Hang();
        await p.Next<DisconnectedEvent>();
        p.Network.Forget("#a");
        await (await p.AcceptLater() is var next ? Greet(next) : Task.CompletedTask);
        Assert.Equal("JOIN #b", await next.Expect("JOIN"));

        static async Task Greet(PretendConnection server)
        {
            await server.Expect("USER");
            server.Send(":s 001 me :Hi", ":s 376 me :End");
        }
    }

    [Fact]
    public async Task Connecting_while_leaving_lets_nobody_wait()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        await p.Arrive();
        var leaving = p.Network.DisconnectAsync();
        p.Network.Connect();
        await leaving.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await p.Arrive();
    }

    [Fact]
    public async Task A_promise_is_kept_with_the_port_it_was_made_on()
    {
        var promises = new MemorySecurePromiseStore();
        await using var p = new Pretend(new NetworkSettings { Host = "irc.test", Port = 7000, Nick = "me" }, promises);
        p.Network.Connect();
        var server = await p.Accept();
        p.Network.UpdateSettings(new NetworkSettings { Host = "other.test", Port = 9999, Nick = "me" });
        await server.Expect("USER");
        server.Send(":s CAP * LS :sts=duration=1000", ":s 001 me :Hi", ":s 376 me :End");
        await p.Next<ReadyEvent>();
        Assert.Equal(7000, promises.Find("irc.test")!.Port);
        Assert.Null(promises.Find("other.test"));
    }

    [Fact]
    public async Task Asks_by_time_when_the_server_forgot_the_message()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Accept();
        await server.Expect("USER");
        const string Caps = "batch message-tags server-time draft/chathistory";
        server.Send($":s CAP * LS :{Caps}", $":s CAP * ACK :{Caps}", ":s 001 me :Hi", ":s 005 me CHANTYPES=# :ok", ":s 376 me :End");
        await p.Next<ReadyEvent>();
        var asking = p.Network.GetHistoryAsync("#a", HistoryRange.Before, new HistoryPoint(p.Clock.GetUtcNow(), "gone"), 10);
        Assert.Contains("msgid=gone", await server.Expect("CHATHISTORY"));
        server.Send("FAIL CHATHISTORY INVALID_PARAMS BEFORE :No such message");
        Assert.Contains("timestamp=", await server.Expect("CHATHISTORY"));
        server.Send(":s BATCH +1 chathistory #a", "@batch=1;time=2026-12-26T11:00:00.000Z :ann!u@h PRIVMSG #a :old", ":s BATCH -1");
        Assert.Single((await asking.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).Events);
    }
}
