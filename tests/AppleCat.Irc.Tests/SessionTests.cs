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
using System.Text;
using AppleCat.Irc.Protocol;
using AppleCat.Irc.Session;
using Microsoft.Extensions.Time.Testing;

namespace AppleCat.Irc.Tests;

/// <summary>A session with a pretend server. Lines go in; what comes out is kept.</summary>
internal sealed class Tester
{
    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));

    public IrcSession Session { get; }

    public List<string> Sent { get; } = [];

    public List<IrcEvent> Events { get; } = [];

    public List<SessionEffect> Others { get; } = [];

    public Tester(LoginDetails? login = null, bool isSecure = true, string[]? otherNicks = null)
    {
        Session = new IrcSession(new SessionOptions
        {
            Nick = "me",
            Login = login,
            IsSecure = isSecure,
            IsPrivate = isSecure,
            OtherNicks = [.. otherNicks ?? []],
            Clock = Clock,
            Random = new Random(1),
            CtcpReply = q => CtcpReplies.Answer(q, ["PING", "VERSION"], n => n switch { "PING" => CtcpReplies.Asked, "VERSION" => "Test", _ => null }),
        });
        Do(Session.Start());
    }

    private Tester(IrcSession session)
    {
        Session = session;
        Do(Session.Start());
    }

    /// <summary>With a session made for the test.</summary>
    public static Tester For(IrcSession session) => new(session);

    public static Tester Ready(string capabilities = "", string rules = "")
    {
        var tester = new Tester();
        tester.Server(
            $":s CAP * LS :{capabilities}",
            capabilities.Length > 0 ? $":s CAP * ACK :{capabilities}" : "",
            ":s 001 me :Welcome me!user@host",
            $":s 005 me CHANTYPES=# {rules} :are supported",
            ":s 376 me :End");
        tester.Clear();
        return tester;
    }

    public Tester Server(params string[] lines)
    {
        foreach (var line in lines.Where(l => l.Length > 0))
        {
            Assert.True(IrcMessage.TryParse(line, out var message), line);
            Do(Session.Receive(message));
        }

        return this;
    }

    public void Do(ImmutableArray<SessionEffect> effects)
    {
        foreach (var effect in effects)
        {
            switch (effect)
            {
                case SendEffect send:
                    if (send.SendId is null)
                    {
                        Session.Leaving(send.Lines, null);
                    }

                    Sent.AddRange(send.Lines.Select(l => l.ToLine()));
                    break;
                case RaiseEffect raise:
                    Assert.IsNotType<LineSkippedEvent>(raise.Event);
                    Events.Add(raise.Event);
                    break;
                default:
                    Others.Add(effect);
                    break;
            }
        }
    }

    public ImmutableArray<long> Say(string target, string text, MessageKind kind = MessageKind.Message, bool written = true)
    {
        var (ids, effects) = Session.Say(target, text, kind);
        Do(effects);
        if (written)
        {
            foreach (var id in ids)
            {
                Do(Session.Written(id));
            }
        }

        return ids;
    }

    public T One<T>() where T : IrcEvent => Assert.Single(Events.OfType<T>());

    public void Clear()
    {
        Sent.Clear();
        Events.Clear();
        Others.Clear();
    }
}

public sealed class SessionTests
{
    private static LoginDetails Login(bool optional = false) => new() { Account = "acc", Password = "pw", IsOptional = optional };

    // ---- Getting in.

    [Fact]
    public void Registers_with_a_server_that_knows_nothing_new()
    {
        var t = new Tester();
        Assert.Equal(["CAP LS 302", "NICK me", "USER applecat 0 * me"], t.Sent);
        t.Server(":s 421 me CAP :Unknown command", "PING :123", ":s 001 me :Welcome", ":s 422 me :No MOTD");
        Assert.Contains("PONG 123", t.Sent);
        Assert.Equal("me", t.One<RegisteredEvent>().Nick);
        t.One<ReadyEvent>();
    }

    [Fact]
    public void Ends_negotiation_once_everything_is_answered()
    {
        var t = new Tester();
        t.Server(":s CAP * LS * :server-time batch unknown/thing");
        Assert.DoesNotContain(t.Sent, l => l.StartsWith("CAP REQ", StringComparison.Ordinal));
        t.Server(":s CAP * LS :echo-message");
        Assert.Contains("CAP REQ :server-time batch echo-message", t.Sent);
        t.Server(":s CAP * NAK :server-time batch echo-message");
        Assert.DoesNotContain("CAP END", t.Sent);
        t.Server(":s CAP * ACK :server-time", ":s CAP * NAK :batch", ":s CAP * ACK :echo-message ");
        Assert.Single(t.Sent, "CAP END");
        Assert.True(t.Session.Has("echo-message"));
        Assert.False(t.Session.Has("batch"));
    }

    [Fact]
    public void Logs_in_with_plain_when_encrypted()
    {
        var t = new Tester(Login());
        t.Server(":s CAP * LS :sasl=PLAIN", ":s CAP * ACK :sasl", "AUTHENTICATE +");
        Assert.Equal("AUTHENTICATE " + Convert.ToBase64String("acc\0acc\0pw"u8), t.Sent[^1]);
        t.Server(":s 900 * me!u@h acc :You are now logged in", ":s 903 * :ok");
        Assert.Equal("CAP END", t.Sent[^1]);
        Assert.Equal("acc", t.One<OwnAccountChangedEvent>().Account);
    }

    [Fact]
    public void Never_sends_a_password_unencrypted()
    {
        var t = new Tester(Login(), isSecure: false);
        t.Server(":s CAP * LS :sasl=PLAIN", ":s CAP * ACK :sasl");
        Assert.DoesNotContain(t.Sent, l => l.StartsWith("AUTHENTICATE", StringComparison.Ordinal));
        Assert.Equal(LoginFailure.NotSafe, t.One<LoginFailedEvent>().Failure);
        Assert.IsType<EndEffect>(Assert.Single(t.Others));
    }

    [Fact]
    public void Success_without_proof_is_a_failure()
    {
        var t = new Tester(Login());
        t.Server(":s CAP * LS :sasl=SCRAM-SHA-256", ":s CAP * ACK :sasl", "AUTHENTICATE +", ":s 903 * :ok");
        Assert.Equal(LoginFailure.ServerNotProven, t.One<LoginFailedEvent>().Failure);
        Assert.DoesNotContain("CAP END", t.Sent);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void A_refused_login_ends_it_unless_optional(bool optional, bool goesOn)
    {
        var t = new Tester(Login(optional));
        t.Server(":s CAP * LS :sasl=PLAIN", ":s CAP * ACK :sasl", "AUTHENTICATE +", ":s 904 * :failed");
        Assert.Equal(LoginFailure.Refused, t.One<LoginFailedEvent>().Failure);
        Assert.Equal(goesOn, t.Sent.Contains("CAP END"));
        Assert.Equal(!goesOn, t.Others.OfType<EndEffect>().Any());
    }

    [Fact]
    public void A_server_without_logins_is_worth_trying_again()
    {
        var t = new Tester(Login());
        t.Server(":s CAP * LS :batch", ":s CAP * ACK :batch");
        Assert.Equal(SessionEnd.LoginUnavailable, Assert.IsType<EndEffect>(Assert.Single(t.Others)).Reason);
    }

    [Fact]
    public void Tries_the_next_method_when_the_server_named_none()
    {
        var t = new Tester(Login());
        t.Server(":s CAP * LS :sasl", ":s CAP * ACK :sasl");
        Assert.Equal("AUTHENTICATE SCRAM-SHA-256", t.Sent[^1]);
        t.Server(":s 908 * PLAIN,EXTERNAL :are available", ":s 904 * :failed");
        Assert.Equal("AUTHENTICATE PLAIN", t.Sent[^1]);
    }

    [Fact]
    public void Long_answers_are_sent_in_parts()
    {
        var t = new Tester(new LoginDetails { Account = "a", Password = new string('p', 296) });
        t.Server(":s CAP * LS :sasl=PLAIN", ":s CAP * ACK :sasl", "AUTHENTICATE +");

        // 300 bytes make exactly 400 characters, so an empty part has to follow.
        Assert.Equal("AUTHENTICATE +", t.Sent[^1]);
        Assert.Equal(400, t.Sent[^2]["AUTHENTICATE ".Length..].Length);
    }

    [Fact]
    public void An_unencrypted_connection_follows_the_server_to_the_secure_port()
    {
        var t = new Tester(isSecure: false);
        t.Server(":s CAP * LS :sts=port=6697,duration=100 batch");
        Assert.Equal(6697, Assert.IsType<UpgradeEffect>(Assert.Single(t.Others)).Port);
        Assert.DoesNotContain(t.Sent, l => l.StartsWith("CAP REQ", StringComparison.Ordinal));
        var secure = new Tester();
        secure.Server(":s CAP * LS :sts=port=6697,duration=100");
        Assert.Equal(TimeSpan.FromSeconds(100), Assert.IsType<StaySecureEffect>(Assert.Single(secure.Others)).Duration);
    }

    // ---- Nicks.

    [Fact]
    public void Tries_other_nicks_then_numbers()
    {
        var t = new Tester(otherNicks: ["me2"]);
        t.Server(":s 433 * me :in use");
        Assert.Equal("NICK me2", t.Sent[^1]);
        t.Server(":s 433 * me2 :in use");
        Assert.Matches("^NICK me[0-9]{3}$", t.Sent[^1]);
        t.Server(":s 432 * me :bad");
        Assert.Matches("^NICK Guest[0-9]{3}$", t.Sent[^1]);
    }

    [Fact]
    public void Takes_the_wanted_nick_back_when_it_is_free()
    {
        var t = new Tester(otherNicks: ["me2"]);
        t.Server(":s 433 * me :in use", ":s 001 me2 :Hi", ":s 376 me2 :End", ":me2!u@h JOIN #a", ":me!x@y JOIN #a", ":me!x@y QUIT :bye");
        Assert.Equal("NICK me", t.Sent[^1]);
        t.Server(":me2!u@h NICK me");
        Assert.Equal("me", t.Session.Nick);
        Assert.Equal("me", Assert.Single(t.Session.Snapshot("#a")!.Members).User.Nick);
    }

    [Fact]
    public void Leaves_nicks_to_a_bouncer()
    {
        var t = new Tester(otherNicks: ["me2"]);
        t.Server(":s CAP * LS :znc.in/self-message", ":s 433 * me :in use", ":s 001 me2 :Hi", ":s 376 me2 :End");
        t.Clear();
        t.Clock.Advance(TimeSpan.FromMinutes(2));
        t.Do(t.Session.Tick());
        Assert.Empty(t.Sent);
    }

    [Theory]
    [InlineData(":s 400 me NICK :Not allowed", "Nick")]
    [InlineData(":s FAIL NICK RESERVED :Not allowed", "Reserved")]
    public void A_command_or_a_reason_is_not_the_refused_nick(string line, string second)
    {
        var t = Tester.Ready();
        t.Do(t.Session.ChangeNick("Ann"));
        t.Do(t.Session.ChangeNick(second));
        t.Server(line);
        Assert.Equal("Ann", t.One<NickRefusedEvent>().Nick);
        t.Server($":me!u@h NICK {second}");
        Assert.Equal(second, t.Session.GrantedNick);
    }

    [Theory]
    [InlineData(":s 433 me Ann :In use", false)]
    [InlineData(":s 484 me :Restricted", true)]
    public void A_refused_nick_and_the_one_we_already_have_do_not_linger(string line, bool wait)
    {
        var t = Tester.Ready();
        t.Do(t.Session.ChangeNick("Ann"));
        t.Do(t.Session.ChangeNick("me"));
        t.Server(line);
        if (wait)
        {
            t.Clock.Advance(TimeSpan.FromSeconds(61));
            t.Do(t.Session.Tick());
        }

        t.Clear();
        t.Server(":me!u@h NICK Guest", ":me!x@y QUIT :bye");
        Assert.Empty(t.Sent);
    }

    [Fact]
    public void Each_nick_has_a_minute_to_be_answered()
    {
        var t = Tester.Ready();
        t.Do(t.Session.ChangeNick("Ann"));
        t.Clock.Advance(TimeSpan.FromSeconds(45));
        t.Do(t.Session.ChangeNick("Bob"));
        t.Clock.Advance(TimeSpan.FromSeconds(16));
        t.Do(t.Session.Tick());
        t.Server(":s 447 me :No nick changes");
        Assert.Equal("Bob", t.One<NickRefusedEvent>().Nick);
        t.Clear();
        t.Server(":me!u@h NICK Guest");
        Assert.Empty(t.Sent);
    }

    [Theory]
    [InlineData("abcde\U0001F600", 9, "433", "abcde[0-9]{3}")]
    [InlineData("abcdef\u0301", 9, "433", "abcde[0-9]{3}")]
    [InlineData("abcdef", 6, "433", "abc[0-9]{3}")]
    [InlineData("abcdef", 4, "432", "G[0-9]{3}")]
    [InlineData("abcdef", 2, "433", "a[0-9]")]
    public void A_generated_nick_has_whole_characters_and_fits_the_limit(string nick, int limit, string code, string expected)
    {
        var t = Tester.For(new IrcSession(new SessionOptions { Nick = nick }));
        t.Server($":s 005 * NICKLEN={limit} :ok", $":s {code} * {nick} :Try another");
        Assert.Matches("^NICK " + expected + "$", t.Sent[^1]);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void A_nick_lost_in_a_split_is_left_alone_for_ten_minutes(bool monitor, bool batch)
    {
        var t = new Tester(otherNicks: ["me2"]);
        t.Server(":s CAP * LS :batch", ":s CAP * ACK :batch", ":s 433 * me :in use", ":s 001 me2 :Hi",
            monitor ? ":s 005 me MONITOR=100 :ok" : "", ":s 376 me2 :End", monitor ? ":s 730 me :me!x@y" : ":s 303 me2 :me",
            ":me2!u@h JOIN #a", ":me!x@y JOIN #a");
        t.Clear();
        if (batch)
        {
            t.Server(":s BATCH +s netsplit a.net b.net", "@batch=s :me!x@y QUIT :Gone", ":s BATCH -s");
        }
        else
        {
            t.Server(":me!x@y QUIT :*.net *.split");
        }

        Assert.True(t.One<QuitEvent>().IsNetsplit);
        Assert.Empty(t.Sent);
        t.Clock.Advance(TimeSpan.FromMinutes(9));
        t.Do(t.Session.Tick());
        t.Server(monitor ? ":s 731 me2 :me" : ":s 303 me2 :");
        Assert.DoesNotContain("NICK me", t.Sent);
        t.Clear();
        t.Clock.Advance(TimeSpan.FromMinutes(1));
        t.Do(t.Session.Tick());
        Assert.Equal(["ISON me"], t.Sent);
        t.Server(":s 303 me2 :");
        Assert.Equal(["ISON me", "NICK me"], t.Sent);
        Assert.Empty(t.Events.OfType<ServerReplyEvent>());
    }

    [Fact]
    public void A_nick_back_after_a_split_can_still_be_taken_after_a_real_quit()
    {
        var t = new Tester(otherNicks: ["me2"]);
        t.Server(":s 433 * me :in use", ":s 001 me2 :Hi", ":s 005 me2 MONITOR=100 :ok", ":s 376 me2 :End");
        t.Clear();
        t.Server(":me!x@y QUIT :one.net two.net", ":s 731 me2 :me", ":s 730 me2 :me!x@y");
        t.Clock.Advance(TimeSpan.FromMinutes(11));
        t.Do(t.Session.Tick());
        Assert.Empty(t.Sent);
        t.Server(":me!x@y QUIT :bye");
        Assert.Equal(["NICK me"], t.Sent);
    }

    [Theory]
    [InlineData(":me!u@h PART #a")]
    [InlineData(":op!u@h KICK #a me")]
    [InlineData(":me!u@h JOIN #a")]
    public void A_list_we_stop_reading_does_not_keep_people_away(string stop)
    {
        var t = Tester.Ready("away-notify");
        t.Server(":me!u@h JOIN #a", ":s 353 me = #a :me ann", ":ann!u@h AWAY :Out");
        Assert.Contains("ann", t.Session.WhoIsAway().People.Keys);
        t.Server(stop);
        Assert.Empty(t.Session.WhoIsAway().People);
    }

    [Fact]
    public void A_member_of_an_unfinished_list_stays_known_when_another_channel_closes()
    {
        var t = Tester.Ready("away-notify account-notify");
        t.Server(":me!u@h JOIN #a", ":ann!u@h JOIN #a", ":ann!u@h ACCOUNT abc", ":ann!u@h AWAY :Out",
            ":me!u@h JOIN #b", ":s 353 me = #b :me ann", ":me!u@h PART #a", ":s 366 me #b :End");
        var ann = t.Session.Snapshot("#b")!.Members.Single(m => m.User.Nick == "ann").User;
        Assert.Equal(("abc", "Out"), (ann.Account, ann.Away?.Reason));
    }

    [Fact]
    public void A_new_case_mapping_applies_to_names_already_on_the_way()
    {
        var t = Tester.Ready();
        t.Server(":me!u@h JOIN #a", ":s 353 me = #a :me a[", ":s 005 me CASEMAPPING=ascii :ok",
            ":s 353 me = #a :a{", ":s 366 me #a :End");
        Assert.Equal(["a[", "a{", "me"], t.Session.Snapshot("#a")!.Members.Select(m => m.User.Nick).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(2036)]
    [InlineData(2029)]
    public void Replies_leave_room_for_the_longest_label(int length)
    {
        var t = Tester.Ready("message-tags labeled-response batch");
        var id = new string('a', length);
        t.Do(t.Session.Say("#a", "hi", MessageKind.Message, id).Effects);
        var sent = Assert.Single(t.Sent);
        Assert.True(IrcMessage.TryParse(sent, out var line));
        Assert.Equal(id, line.Tags["+reply"]);
        Assert.Equal("s1", line.Tags["label"]);
        Assert.DoesNotContain("+draft/reply", line.Tags.Keys);
        Assert.InRange(Encoding.UTF8.GetByteCount(sent[..(sent.IndexOf(' ', StringComparison.Ordinal) + 1)]), 1, 4096);
    }

    [Theory]
    [InlineData(5000, 2)]
    [InlineData(1, 480)]
    [InlineData(4065, 2)]
    public void A_reply_that_cannot_fit_leaves_nothing_waiting(int idLength, int targetLength)
    {
        var t = Tester.Ready("message-tags labeled-response batch");
        var id = new string('a', idLength);
        var target = new string('n', targetLength);
        Assert.Equal("TOO_LONG", Assert.Throws<RequestFailedException>(() => t.Session.Say(target, "hi", MessageKind.Message, id)).Code);
        t.Do(t.Session.ConnectionLost());
        Assert.Empty(t.Events.OfType<SendFailedEvent>());
        Assert.Empty(t.Events.OfType<MessageQueuedEvent>());
        Assert.Empty(t.Sent);
    }

    [Fact]
    public void A_nick_that_cannot_fit_is_never_asked_for()
    {
        var t = Tester.Ready(rules: "MONITOR=1");
        Assert.Equal("TOO_LONG", Assert.Throws<RequestFailedException>(() => t.Session.ChangeNick(new string('n', 600))).Code);
        t.Do(t.Session.WatchFor(["ann"]));
        Assert.Equal(["MONITOR + ann"], t.Sent);
    }

    [Fact]
    public void A_name_that_cannot_fit_in_a_group_is_left_out()
    {
        var t = Tester.Ready(rules: "MONITOR=3");
        t.Do(t.Session.WatchFor(["ann", new string('é', 300), "bob"]));
        Assert.Equal(["MONITOR + ann,bob"], t.Sent);
    }

    // ---- Channels.

    [Fact]
    public void Knows_who_is_in_a_channel()
    {
        var t = Tester.Ready("extended-join multi-prefix", "PREFIX=(ohv)@%+");
        t.Server(":me!u@h JOIN #A * :Me", ":s 332 me #a :Topic here", ":s 353 me = #a :@+ann bob me", ":s 366 me #a :End");
        var channel = t.Session.Snapshot("#a")!;
        Assert.Equal("#A", channel.Name);
        Assert.Equal("Topic here", channel.Topic);
        Assert.Equal("@+", channel.Members.Single(m => m.User.Nick == "ann").Status);

        t.Server(":cat!c@h JOIN #a catacc :Cat", ":ann!a@h MODE #a -o+v ann cat", ":bob!b@h NICK bobby", ":cat!c@h PART #a :off");
        channel = t.Session.Snapshot("#a")!;
        Assert.Equal(["ann", "bobby", "me"], channel.Members.Select(m => m.User.Nick).Order());
        Assert.Equal("+", channel.Members.Single(m => m.User.Nick == "ann").Status);
        Assert.Equal("catacc", t.Events.OfType<PartedEvent>().Single().User.Account);

        t.Server(":ann!a@h KICK #a me :out");
        Assert.Null(t.Session.Snapshot("#a"));
        Assert.True(t.One<KickedEvent>().IsSelf);
    }

    [Fact]
    public void A_change_of_case_mapping_keeps_everyone()
    {
        var t = new Tester();
        t.Server(":s 001 me :Hi", ":me!u@h JOIN #a", ":x[]!u@h JOIN #a", ":s 005 me CASEMAPPING=ascii :ok", ":X[]!u@h QUIT :bye");
        Assert.Single(t.Session.Snapshot("#a")!.Members);
    }

    [Theory]
    [InlineData("a.example.net b.example.net", true)]
    [InlineData("*.net *.split", true)]
    [InlineData("Quit: see you.later alligator.now", false)]
    [InlineData("good night.", false)]
    public void Tells_a_netsplit_from_a_quit(string reason, bool isSplit)
    {
        var t = Tester.Ready();
        t.Server(":me!u@h JOIN #a", ":ann!u@h JOIN #a", $":ann!u@h QUIT :{reason}");
        Assert.Equal(isSplit, t.One<QuitEvent>().IsNetsplit);
        Assert.Equal(["#a"], t.One<QuitEvent>().Channels);
    }

    // ---- Messages.

    [Theory]
    [InlineData(":ann!u@h PRIVMSG #a :hi", "#a", MessageKind.Message, "hi", "")]
    [InlineData(":ann!u@h PRIVMSG me :hi", "ann", MessageKind.Message, "hi", "")]
    [InlineData(":ann!u@h PRIVMSG #a :\x01" + "ACTION waves\x01", "#a", MessageKind.Action, "waves", "")]
    [InlineData(":ann!u@h PRIVMSG @#a :ops", "#a", MessageKind.Message, "ops", "@")]
    [InlineData(":irc.example.net NOTICE me :hello", null, MessageKind.Notice, "hello", "")]
    [InlineData(":me!u@h PRIVMSG bob :from elsewhere", "bob", MessageKind.Message, "from elsewhere", "")]
    public void Puts_messages_where_they_belong(string line, string? conversation, MessageKind kind, string text, string onlyFor)
    {
        var t = Tester.Ready("echo-message", "STATUSMSG=@+");
        var message = t.Server(line).One<MessageEvent>();
        Assert.Equal((conversation, kind, text, onlyFor), (message.Conversation, message.Kind, message.Text, message.OnlyFor));
    }

    [Fact]
    public void Shows_what_was_said_at_once_without_echo()
    {
        var t = Tester.Ready();
        var id = Assert.Single(t.Say("#a", "hi", written: false));
        Assert.Empty(t.Events.OfType<MessageEvent>());
        t.Do(t.Session.Written(id));
        Assert.Equal(id, t.One<MessageEvent>().SendId);
    }

    [Fact]
    public void Shows_what_was_said_when_the_server_echoes_it()
    {
        var t = Tester.Ready("echo-message batch labeled-response message-tags");
        var id = Assert.Single(t.Say("#a", "hi"));
        Assert.Equal($"@label=s{id} PRIVMSG #a hi", t.Sent[^1]);
        Assert.Empty(t.Events.OfType<MessageEvent>());
        t.Server($"@label=s{id};msgid=z :me!u@h PRIVMSG #a :hi (filtered)");
        var message = t.One<MessageEvent>();
        Assert.Equal((id, "z", "hi (filtered)"), (message.SendId, message.MessageId, message.Text));
        t.Clock.Advance(TimeSpan.FromMinutes(5));
        t.Do(t.Session.Tick());
        Assert.Empty(t.Events.OfType<SendFailedEvent>());
    }

    [Theory]
    [InlineData("echo-message")]
    [InlineData("echo-message batch labeled-response message-tags")]
    [InlineData("")]
    public void A_message_to_ourselves_shows_once(string capabilities)
    {
        var t = Tester.Ready(capabilities);
        var id = Assert.Single(t.Say("me", "note"));
        t.Server((t.Session.Has("labeled-response") ? $"@label=s{id} " : "") + ":me!u@h PRIVMSG me :note");
        if (capabilities.Length > 0)
        {
            t.Server(":me!u@h PRIVMSG me :note");
        }

        t.One<MessageEvent>();
        t.Server(":me!u@h PRIVMSG me :note");
        Assert.Equal(2, t.Events.OfType<MessageEvent>().Count());
    }

    [Fact]
    public void Says_when_a_message_was_refused()
    {
        var t = Tester.Ready("echo-message");
        var id = Assert.Single(t.Say("#a", "hi"));
        t.Server(":s 404 me #a :Cannot send to channel");
        Assert.Equal((id, false), (t.One<SendFailedEvent>().SendId, t.One<SendFailedEvent>().MayHaveArrived));
        t.Say("#a", "again");
        t.Do(t.Session.ConnectionLost());
        Assert.True(t.Events.OfType<SendFailedEvent>().Last().MayHaveArrived);
    }

    [Fact]
    public void A_message_never_confirmed_is_reported()
    {
        var t = Tester.Ready("echo-message");
        t.Say("#a", "hi");
        t.Clock.Advance(TimeSpan.FromSeconds(61));
        t.Do(t.Session.Tick());
        Assert.True(t.One<SendFailedEvent>().MayHaveArrived);
    }

    [Fact]
    public void Splits_what_would_be_cut_on_the_way()
    {
        var t = Tester.Ready();
        t.Say("#a", string.Join(' ', Enumerable.Repeat("wörd", 300)));
        Assert.True(t.Sent.Count > 2);
        Assert.All(t.Sent, l => Assert.InRange(Encoding.UTF8.GetByteCount(":me!user@host " + l), 1, 510));
    }

    [Fact]
    public void Answers_questions_from_programs_but_not_floods_of_them()
    {
        var t = Tester.Ready();
        t.Server(":ann!u@h PRIVMSG me :\x01VERSION\x01", ":ann!u@h PRIVMSG #a :\x01VERSION\x01");
        Assert.Equal(["NOTICE ann :\x01VERSION Test\x01"], t.Sent);
        t.Server([.. Enumerable.Repeat(":ann!u@h PRIVMSG me :\x01PING 1\x01", 9)]);
        Assert.Equal(3, t.Sent.Count);
        Assert.Empty(t.Events.OfType<MessageEvent>());
    }

    [Fact]
    public void Replies_are_the_users_own_and_nothing_an_asker_wrote_is_filled_in()
    {
        static string? Ask(string command, string argument = "") => CtcpReplies.Answer(new(new IrcSource("ann", "u", "h"), command, argument),
            ["VERSION", "TIME", "PING"], n => n switch { "VERSION" => "cat $N", "TIME" => "", "PING" => "$*", _ => null }, t => t.Replace("$N", "me", StringComparison.Ordinal));
        Assert.Equal("cat me", Ask("VERSION"));
        Assert.Null(Ask("TIME"));
        Assert.Null(Ask("FINGER"));
        Assert.Equal("$N 5", Ask("PING", "$N 5"));
        Assert.Equal("ACTION CLIENTINFO PING VERSION", Ask("CLIENTINFO"));
        Assert.True(CtcpReplies.IsName("X-CAT") && !CtcpReplies.IsName("DCC") && !CtcpReplies.IsName("A B"));
    }

    // ---- History.

    [Fact]
    public void A_deletion_in_private_history_belongs_to_the_same_chat_as_the_message()
    {
        var t = Tester.Ready("batch message-tags");
        t.Server(":s BATCH +p chathistory Ann",
            "@batch=p :Ann!u@h REDACT oldme m1",
            "@batch=p :oldme!u@h REDACT Ann m2",
            ":s BATCH -p", ":Ann!u@h REDACT me m3", ":me!u@h REDACT Ann m4", ":Ann!u@h REDACT #a m5");
        Assert.Equal([("Ann", "m1", true), ("Ann", "m2", true), ("Ann", "m3", false), ("Ann", "m4", false), ("#a", "m5", false)],
            t.Events.OfType<RedactedEvent>().Select(e => (e.Conversation, e.MessageId, e.IsHistory)));
    }

    [Fact]
    public void Replayed_lines_change_nothing_and_get_no_answer()
    {
        var t = Tester.Ready("batch server-time message-tags");
        t.Server(
            ":me!u@h JOIN #a", ":ann!u@h JOIN #a",
            ":s BATCH +1 chathistory #a",
            "@batch=1;time=2026-12-25T10:00:00.000Z :ann!u@h QUIT :gone",
            "@batch=1;time=2026-12-25T10:00:01.000Z :ann!u@h PRIVMSG me :\x01VERSION\x01",
            "@batch=1;time=2026-12-25T10:00:02.000Z;msgid=q :ann!u@h PRIVMSG #a :old",
            ":s BATCH -1");
        Assert.Empty(t.Sent);
        Assert.Equal(2, t.Session.Snapshot("#a")!.Members.Length);
        var message = t.One<MessageEvent>();
        Assert.True(message.IsHistory);
        Assert.Equal(new DateTimeOffset(2026, 12, 25, 10, 0, 2, TimeSpan.Zero), message.Time);
    }

    [Fact]
    public void A_line_far_behind_the_servers_clock_is_history()
    {
        var t = Tester.Ready("server-time");

        // This server's clock is an hour slow, which isn't the same thing.
        t.Server("@time=2026-12-26T11:00:00.000Z :ann!u@h PRIVMSG #a :now", "@time=2026-12-26T10:40:00.000Z :ann!u@h PRIVMSG #a :before");
        Assert.Equal([false, true], t.Events.OfType<MessageEvent>().Select(m => m.IsHistory));
    }

    [Fact]
    public void Behind_a_bouncer_a_slow_clock_of_the_network_makes_nothing_old()
    {
        var t = Tester.Ready("server-time", "BOUNCER_NETID=1");
        t.Server(":s CAP me NEW :soju.im/bouncer-networks", "@time=2026-12-26T12:00:00.000Z :s PONG s :x");
        Assert.True(t.Session.IsBouncer);

        // The bouncer's own clock is right, and the one of the network's server is a quarter of an hour slow.
        t.Server("@time=2026-12-26T11:45:00.000Z :ann!u@h PRIVMSG #a :now", "@time=2026-12-26T11:45:01.000Z :bob!u@h PRIVMSG #a :and now",
            "@time=2026-12-26T12:00:02.000Z :BouncerServ!b@bouncer.host NOTICE me :mine", "@time=2026-12-26T11:45:03.000Z :ann!u@h PRIVMSG #a :still",
            "@time=2026-12-26T11:20:00.000Z :ann!u@h PRIVMSG #a :before");
        Assert.Equal([("now", false), ("and now", false), ("mine", false), ("still", false), ("before", true)],
            t.Events.OfType<MessageEvent>().Select(m => (m.Text, m.IsHistory)));
    }

    [Fact]
    public void What_a_bouncer_plays_on_arrival_without_a_batch_is_old()
    {
        var t = Tester.Ready("server-time", "BOUNCER_NETID=1");
        t.Server(":s CAP me NEW :soju.im/bouncer-networks", "@time=2026-12-26T12:00:00.000Z :*status!s@znc.in NOTICE me :hi",
            "@time=2026-12-26T10:00:00.000Z :ann!u@h PRIVMSG #a :one", "@time=2026-12-26T11:00:00.000Z :ann!u@h PRIVMSG #a :two");
        Assert.Equal([false, true, true], t.Events.OfType<MessageEvent>().Select(m => m.IsHistory));
    }

    [Fact]
    public void A_batch_that_never_ends_is_still_shown()
    {
        var t = Tester.Ready("batch message-tags");
        t.Server(":s BATCH +1 chathistory #a", "@batch=1 :ann!u@h PRIVMSG #a :one");
        Assert.Empty(t.Events);
        t.Clock.Advance(TimeSpan.FromSeconds(31));
        t.Do(t.Session.Tick());
        t.Server("@batch=1 :ann!u@h PRIVMSG #a :two", ":s BATCH -1");
        Assert.Equal(["one", "two"], t.Events.OfType<MessageEvent>().Select(m => m.Text));
    }

    [Fact]
    public void An_unfinished_list_of_conversations_is_not_an_empty_answer()
    {
        var t = Tester.Ready("batch draft/chathistory");
        t.Do(t.Session.AskConversations(t.Session.Now.AddDays(-1), t.Session.Now, 100).Effects);
        t.Server(":s BATCH +t draft/chathistory-targets");
        t.Clock.Advance(TimeSpan.FromSeconds(31));
        t.Do(t.Session.Tick());
        var answer = Assert.Single(t.Others.OfType<AnswerEffect>());
        Assert.Equal("INCOMPLETE", answer.Code);
        Assert.False(answer.IsEnd);
        t.Server("@batch=t :s CHATHISTORY TARGETS ann 2026-12-26T11:00:00Z", ":s BATCH -t", ":s CHATHISTORY TARGETS bob 2026-12-26T11:00:00Z");
        Assert.Empty(t.Events);
        Assert.Single(t.Others);
    }

    [Fact]
    public void A_late_list_of_conversations_does_not_fill_the_server_buffer()
    {
        var t = Tester.Ready("batch draft/chathistory");
        t.Server(":s BATCH +t draft/chathistory-targets", "@batch=t :s CHATHISTORY TARGETS ann 2026-12-26T11:00:00Z", ":s BATCH -t");
        Assert.Empty(t.Events);
    }

    [Theory]
    [InlineData("time")]
    [InlineData("name")]
    [InlineData("room")]
    [InlineData("size")]
    public void An_unfinished_page_is_shown_but_does_not_count_as_a_page(string why)
    {
        var t = Tester.Ready("batch draft/chathistory");
        t.Do(t.Session.AskHistory("#a", HistoryRange.Latest, null, 10).Effects);
        t.Server(":s BATCH +a chathistory #a", "@batch=a :ann!u@h PRIVMSG #a :old");
        switch (why)
        {
            case "time":
                t.Clock.Advance(TimeSpan.FromSeconds(31));
                t.Do(t.Session.Tick());
                break;
            case "name": t.Server(":s BATCH +a chathistory #a"); break;
            case "room":
                for (var i = 0; i < 200; i++)
                {
                    t.Server($":s BATCH +x{i} chathistory #b");
                }

                break;
            case "size":
                var line = "@batch=a :s NOTICE #a :" + new string('a', 512);
                for (var i = 0; i < 10_000; i++)
                {
                    t.Server(line);
                }

                break;
        }

        var answer = Assert.Single(t.Others.OfType<AnswerEffect>());
        Assert.Equal("INCOMPLETE", answer.Code);
        Assert.False(answer.IsEnd);
        Assert.Empty(answer.Events);
        var first = Assert.IsType<MessageEvent>(t.Events[0]);
        Assert.True(first.IsHistory);
        Assert.Equal("old", first.Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_page_that_keeps_coming_can_take_more_than_a_minute(bool inside)
    {
        var t = Tester.Ready("batch draft/chathistory labeled-response message-tags");
        t.Do(t.Session.AskHistory("#a", HistoryRange.Latest, null, 10).Effects);
        if (inside)
        {
            t.Server("@label=q1 :s BATCH +l labeled-response");
            t.Clock.Advance(TimeSpan.FromSeconds(20));
            t.Server("@batch=l :s BATCH +a chathistory #a");
        }
        else
        {
            t.Server(":s BATCH +a chathistory #a");
        }

        for (var i = 0; i < 4; i++)
        {
            t.Clock.Advance(TimeSpan.FromSeconds(20));
            t.Do(t.Session.Tick());
            Assert.Empty(t.Others);
            t.Server($"@batch=a :ann!u@h PRIVMSG #a :line {i}");
        }

        t.Clock.Advance(TimeSpan.FromSeconds(10));
        t.Do(t.Session.Tick());
        Assert.Empty(t.Others);
        t.Server(inside ? "@batch=l :s BATCH -a" : ":s BATCH -a", inside ? ":s BATCH -l" : "");
        var page = Assert.Single(t.Others.OfType<AnswerEffect>());
        Assert.Null(page.Code);
        Assert.Equal(4, page.Events.Length);
        Assert.Empty(t.Events);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void History_that_began_before_asking_cannot_answer(bool beforeQueue)
    {
        var t = Tester.Ready("batch draft/chathistory");
        const string Open = ":s BATCH +old chathistory #a";
        if (beforeQueue)
        {
            t.Server(Open);
        }

        var request = t.Session.AskHistory("#a", HistoryRange.Latest, null, 10);
        if (!beforeQueue)
        {
            t.Server(Open);
        }

        t.Do(request.Effects);
        t.Server("@batch=old :ann!u@h PRIVMSG #a :old", ":s BATCH -old");
        Assert.Empty(t.Others);
        Assert.Equal("old", t.One<MessageEvent>().Text);
        t.Server(":s BATCH +new chathistory #a", "@batch=new :ann!u@h PRIVMSG #a :new", ":s BATCH -new");
        var answer = Assert.Single(t.Others.OfType<AnswerEffect>());
        Assert.Equal(request.Id, answer.Id);
        Assert.Equal("new", Assert.IsType<MessageEvent>(Assert.Single(answer.Events)).Text);
    }

    [Theory]
    [InlineData("@label=q1 :s ACK")]
    [InlineData(":s FAIL CHATHISTORY MESSAGE_ERROR #a :No")]
    [InlineData(":s BATCH +a chathistory #a", ":s BATCH -a")]
    public void A_queued_question_cannot_be_answered_yet(params string[] lines)
    {
        var t = Tester.Ready("batch draft/chathistory labeled-response message-tags");
        var request = t.Session.AskHistory("#a", HistoryRange.Latest, null, 10);
        t.Server(lines);
        Assert.Empty(t.Others);
        t.Do(request.Effects);
        t.Server("@label=q1 :s ACK");
        Assert.True(Assert.Single(t.Others.OfType<AnswerEffect>()).IsEnd);
    }

    [Fact]
    public void A_bouncer_must_wait_until_the_question_goes_out()
    {
        var t = Tester.Ready("soju.im/bouncer-networks");
        var request = t.Session.AskBouncer("CHANGENETWORK", "42", null);
        Assert.Empty(t.Session.AskBouncer("CHANGENETWORK", "43", null).Effects);
        t.Server(":s BOUNCER CHANGENETWORK 42");
        Assert.Empty(t.Others);
        t.Do(request.Effects);
        t.Server(":s BOUNCER CHANGENETWORK 42");
        Assert.Equal(request.Id, Assert.Single(t.Others.OfType<AnswerEffect>()).Id);
        Assert.Equal("BOUNCER CHANGENETWORK 43", t.Sent[^1]);
    }

    [Fact]
    public void A_late_label_cannot_answer_a_question_after_labels_are_turned_off()
    {
        var t = Tester.Ready("batch draft/chathistory labeled-response message-tags");
        t.Do(t.Session.AskHistory("#a", HistoryRange.Latest, null, 10).Effects);
        Assert.StartsWith("@label=q1 ", Assert.Single(t.Sent), StringComparison.Ordinal);
        t.Clock.Advance(TimeSpan.FromSeconds(61));
        t.Do(t.Session.Tick());
        Assert.Equal("TIMEOUT", Assert.Single(t.Others.OfType<AnswerEffect>()).Code);
        t.Server(":s CAP me DEL :labeled-response");
        t.Clear();

        var next = t.Session.AskHistory("#a", HistoryRange.Before, new HistoryPoint(t.Session.Now), 20);
        t.Do(next.Effects);
        Assert.StartsWith("CHATHISTORY BEFORE #a ", Assert.Single(t.Sent), StringComparison.Ordinal);
        t.Server("@label=q1 :s ACK", "@label=q1 :s 421 me CHATHISTORY :Unknown command",
            "@label=q1 :s BATCH +old chathistory #a", "@batch=old :ann!u@h PRIVMSG #a :old", ":s BATCH -old");
        Assert.Empty(t.Others);
        var late = t.One<MessageEvent>();
        Assert.True(late.IsHistory);
        Assert.Equal("old", late.Text);

        t.Server(":s BATCH +new chathistory #a", "@batch=new :ann!u@h PRIVMSG #a :new", ":s BATCH -new");
        var answer = Assert.Single(t.Others.OfType<AnswerEffect>());
        Assert.Equal(next.Id, answer.Id);
        Assert.Equal("new", Assert.IsType<MessageEvent>(Assert.Single(answer.Events)).Text);
    }

    [Fact]
    public void A_late_page_without_a_label_is_only_shown()
    {
        var t = Tester.Ready("batch draft/chathistory");
        t.Do(t.Session.AskHistory("#a", HistoryRange.Latest, null, 10).Effects);
        var next = t.Session.AskHistory("#A", HistoryRange.Before, new HistoryPoint(t.Session.Now), 20);
        t.Clock.Advance(TimeSpan.FromSeconds(61));
        t.Do(t.Session.Tick());
        Assert.Equal("TIMEOUT", Assert.Single(t.Others.OfType<AnswerEffect>()).Code);
        t.Clear();
        t.Server(":s BATCH +b chathistory #b", ":s BATCH -b",
            ":s BATCH +old chathistory #a", "@batch=old :ann!u@h PRIVMSG #a :old", ":s BATCH -old");
        Assert.Empty(t.Others);
        var late = t.One<MessageEvent>();
        Assert.True(late.IsHistory);
        Assert.Equal("old", late.Text);
        t.Server(":s BATCH +new chathistory #a", "@batch=new :ann!u@h PRIVMSG #a :new", ":s BATCH -new");
        var answer = Assert.Single(t.Others.OfType<AnswerEffect>());
        Assert.Equal(next.Id, answer.Id);
        Assert.Equal("new", Assert.IsType<MessageEvent>(Assert.Single(answer.Events)).Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_old_question_stops_counting_after_its_answer_or_five_minutes(bool answered)
    {
        var t = Tester.Ready("batch draft/chathistory");
        t.Do(t.Session.AskHistory("#a", HistoryRange.Latest, null, 10).Effects);
        t.Clock.Advance(TimeSpan.FromSeconds(61));
        t.Do(t.Session.Tick());
        t.Clear();
        if (answered)
        {
            t.Server(":s BATCH +old chathistory #a", ":s BATCH -old");
        }
        else
        {
            t.Clock.Advance(TimeSpan.FromMinutes(6));
        }

        var request = t.Session.AskHistory("#a", HistoryRange.Latest, null, 10);
        t.Do(request.Effects);
        t.Server(":s BATCH +new chathistory #a", ":s BATCH -new");
        Assert.Equal(request.Id, Assert.Single(t.Others.OfType<AnswerEffect>()).Id);
    }

    [Fact]
    public void Ending_the_outer_batch_does_not_finish_a_page_inside_it()
    {
        var t = Tester.Ready("batch draft/chathistory labeled-response message-tags");
        t.Do(t.Session.AskHistory("#a", HistoryRange.Latest, null, 10).Effects);
        t.Server("@label=q1 :s BATCH +l labeled-response", "@batch=l :s BATCH +a chathistory #a",
            "@batch=a :ann!u@h PRIVMSG #a :one", ":s BATCH -l");
        var answer = Assert.Single(t.Others.OfType<AnswerEffect>());
        Assert.Equal("INCOMPLETE", answer.Code);
        Assert.False(answer.IsEnd);
        t.Server("@batch=a :ann!u@h PRIVMSG #a :two", "@batch=l :s BATCH -a");
        Assert.Single(t.Others);
        Assert.Equal(["one", "two"], t.Events.OfType<MessageEvent>().Where(m => m.IsHistory).Select(m => m.Text));
    }

    [Theory]
    [InlineData("421")]
    [InlineData("461")]
    public void A_numbered_refusal_starts_the_next_question(string code)
    {
        var t = Tester.Ready("batch draft/chathistory");
        var request = t.Session.AskHistory("#a", HistoryRange.Latest, null, 10);
        t.Server($":s {code} me CHATHISTORY :Too early");
        Assert.Empty(t.Others);
        Assert.Single(t.Events);
        t.Clear();
        t.Do(request.Effects);
        Assert.Empty(t.Session.AskHistory("#b", HistoryRange.Latest, null, 10).Effects);
        t.Server(":s 421 me FOO :Unknown command", ":s 500 me CHATHISTORY :Something else");
        Assert.Empty(t.Others);
        Assert.Equal(2, t.Events.Count);
        t.Clear();
        t.Server($":s {code} me chathistory :No history here");
        var answer = Assert.Single(t.Others.OfType<AnswerEffect>());
        Assert.Equal((request.Id, code, "No history here", false), (answer.Id, answer.Code, answer.Detail, answer.IsEnd));
        Assert.Empty(t.Events);
        Assert.Equal("CHATHISTORY LATEST #b * 10", Assert.Single(t.Sent));
    }

    [Theory]
    [InlineData("403")]
    [InlineData("500")]
    [InlineData("512")]
    public void A_numbered_error_with_the_questions_label_answers_it(string code)
    {
        var t = Tester.Ready("batch draft/chathistory labeled-response message-tags");
        t.Do(t.Session.AskHistory("#a", HistoryRange.Latest, null, 10).Effects);
        t.Server($"@label=q2 :s {code} me #a :Another question", "@label=q2 :s 421 me CHATHISTORY :Another question");
        Assert.Empty(t.Others);
        t.Clear();
        t.Server($"@label=q1 :s {code} me #a :No");
        Assert.Equal(code, Assert.Single(t.Others.OfType<AnswerEffect>()).Code);
        Assert.Empty(t.Events);
    }

    [Fact]
    public void Gathers_whois_into_one_answer()
    {
        var t = Tester.Ready();
        t.Server(
            ":s 311 me Ann ann host * :Ann Real", ":s 319 me ann :@#a #b", ":s 330 me ann annacc :is logged in as",
            ":s 317 me ann 65 1766700000 :idle", ":s 671 me ann :is using TLS", ":s 318 me ann :End");
        var whois = t.One<WhoisEvent>();
        Assert.Equal(("Ann", "annacc", "Ann Real"), (whois.User.Nick, whois.User.Account, whois.User.RealName));
        Assert.Equal(["@#a", "#b"], whois.Channels);
        Assert.Equal(TimeSpan.FromSeconds(65), whois.Idle);
        Assert.True(whois.IsSecure);
    }

    [Theory]
    [InlineData(":s 378 me ann :is connecting from *@host.example.org 203.0.113.9", "203.0.113.9")]
    [InlineData(":s 338 me ann 2001:db8::9 :actually using host", "2001:db8::9")]
    [InlineData(":s 378 me ann :is connecting from 3 places", null)]
    public void Knows_the_address_that_an_answer_to_whois_has(string line, string? address)
    {
        var t = Tester.Ready();
        t.Server(":s 311 me ann ann user/ann * :Ann", line, ":s 318 me ann :End");
        Assert.Equal(address, t.One<WhoisEvent>().User.Address?.ToString());
        Assert.Single(t.One<WhoisEvent>().Other);
    }

    [Fact]
    public void No_line_a_server_could_send_breaks_it()
    {
        var random = new Random(5);
        var t = Tester.Ready("batch echo-message labeled-response message-tags server-time");
        string[] commands =
            ["JOIN", "PART", "KICK", "MODE", "NICK", "QUIT", "TOPIC", "PRIVMSG", "NOTICE", "BATCH", "CAP", "ACCOUNT", "AWAY", "CHGHOST", "INVITE", "FAIL", "AUTHENTICATE", "ACK", "SETNAME", .. Enumerable.Range(0, 1000).Select(n => n.ToString("000", System.Globalization.CultureInfo.InvariantCulture))];
        string[] parts = ["me", "#a", "ann", "*", "", "+o", "+", "-1", "+1", "@#a", "ACK", "LS", "=", "123", "\x01X\x01", "a b c", ":", "é", "@"];
        for (var i = 0; i < 30000; i++)
        {
            var line = $":{parts[random.Next(3)]}!u@h {commands[random.Next(3) == 0 ? random.Next(19) : random.Next(commands.Length)]}";
            for (var p = random.Next(5); p > 0; p--)
            {
                var part = parts[random.Next(parts.Length)];
                line += p == 1 || part.Length == 0 || part.Contains(' ') || part.StartsWith(':') ? " :" + part : " " + part;
            }

            t.Server(line);
            t.Clear();
        }
    }

    [Fact]
    public void Actions_go_out_as_actions()
    {
        var t = Tester.Ready();
        t.Do(t.Session.Say("#a", "waves", MessageKind.Action, null).Effects);
        Assert.Equal("PRIVMSG #a :\u0001ACTION waves\u0001", Assert.Single(t.Sent, l => l.StartsWith("PRIVMSG", StringComparison.Ordinal)));
    }
}
