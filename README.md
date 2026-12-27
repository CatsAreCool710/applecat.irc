# AppleCat.Irc

An IRC client library for .NET 11. It has no interface code, no Windows code and no packages it depends on. AppleCat is built on it, by way of AppleCat.Core, but it knows nothing about AppleCat.

Status: written, with automatic tests passing on Windows, some of them against a real Ergo server. Not yet tried with ZNC or soju, or on Mac or Linux.

## Using it

One `IrcNetwork` looks after one network. It connects, logs in, joins channels and does it again when the connection is lost, until told to stop. Every method can be called from any thread. What happens comes out of `Events`, in order, for one reader.

```csharp
await using var network = new IrcNetwork(new NetworkSettings
{
    Host = "irc.example.org",
    Nick = "ann",
    Channels = [new ChannelToJoin("#cats")],
});
network.Connect();
await foreach (var happened in network.Events.ReadAllAsync())
{
    if (happened is MessageEvent { IsHistory: false, IsOwn: false } message)
    {
        Console.WriteLine($"{message.Sender.Name}: {FormattedText.Strip(message.Text)}");
    }
}
```

Good to know:

- **Your own messages** come back as a `MessageEvent` with the number `SayAsync` returned, or as a `SendFailedEvent`. Until then a `MessageQueuedEvent` stands for them.
- **`IsHistory`** marks anything replayed. Show it, but never alert, answer or act on it.
- **Replayed messages can repeat ones you have.** Compare message IDs. Where there are none, compare time, sender and text. Two lines with different IDs are different, even with the same text.
- **Paging through history:** go on from the oldest or newest event of any kind, not only messages, and stop at `IsEnd`. A page can be all joins, and a short page isn't the last.
- **Clocks differ,** so count from the times on events, never from the computer's own clock.
- **`QuitEvent.IsNetsplit`** can be a guess from the reason, which people can imitate. Use it for wording only.
- **`CapabilitiesChangedEvent`** says what the server can do, such as `draft/chathistory` for `GetHistoryAsync`. Asking for something it can't do throws `RequestFailedException`.
- **A certificate that can't be trusted** ends the attempt with a `CertificateRefusedException` inside `DisconnectedEvent`. Add it to `AcceptedCertificates` if the user accepts it.
- **`ISecurePromiseStore`** should be saved to disk. It remembers servers that said to always use encryption.
- **Raw lines** come with passwords hidden, when `ReportsRawLines` is on.

## Bouncers

Set `Bouncer` in the settings, and leave the server password and account empty.

- **ZNC:** give the user, network and device. Set `SeenUpTo` to the time of the newest message you kept, so its playback module sends the rest. `PlaybackEndedEvent` follows. If two devices share a name, each may miss messages.
- **soju:** the same, with `NetworkId` in place of the name if you know it. Without either, you are connected to soju itself, and `BouncerNetworkEvent` lists its networks. Change them with `AddBouncerNetworkAsync`, `ChangeBouncerNetworkAsync` and `RemoveBouncerNetworkAsync`.
- **Ergo** needs no bouncer setting. Set `Device` in the login. `PERSISTENCE GET` is answered with an `AlwaysOnEvent`.

ZNC's password goes out as typed. Without encryption, others can read it.

## How it is built

- **`Protocol`, `Text`, `Sasl`:** lines, names, server rules, formatting, message splitting, login methods.
- **`Session`:** one connection as a state machine. A line goes in; what to send and what happened come out. No network, threads or clock of its own.
- **`Net`:** sockets, encryption, proxies, the sending queue, the wait between attempts.
- **`IrcNetwork`:** ties them together on a single loop, across reconnects.

- **`Dcc`:** files that go straight from one person to another.

Not included: encrypted DCC, FiSH, OTR and web push. FiSH and OTR can be added from outside, through `NetworkSettings.Cipher`.

## Tests

```sh
scripts/check.sh
```

This runs every check and test. The tests use the [public IRC parser tests](https://github.com/ircdocs/parser-tests), which keep their own license notes, a pretend server with a pretend clock, local sockets with real encryption and proxies, and random lines. Nothing leaves the computer.

Tests against a real [Ergo](https://github.com/ergochat/ergo) server run when `APPLECAT_ERGO` holds the path of its program. They start it for themselves, where only this computer can reach it, and are skipped otherwise.

See [CONTRIBUTING.md](CONTRIBUTING.md) for branches, commits and hooks, and [CHANGELOG.md](CHANGELOG.md) for what changed.

## How AppleCat.Irc is made

Much of AppleCat.Irc's code and text is written with AI coding tools, mainly Claude, directed by its maintainer, a programmer who uses a screen reader every day and decides what goes in and how it works. Changes are built and tested automatically before they are committed, and the maintainer tries them out in AppleCat.

Even so, AI can get things wrong in ways that aren't obvious. If something is off, please [report it](https://github.com/CatsAreCool710/applecat.irc/issues). If software made with AI isn't for you, that's completely fine, and no hard feelings: there are plenty of other good IRC clients.

## License

Copyright (C) 2026 Jeremiah Ticket.

This library is free software under the [GNU General Public License](LICENSE), version 3 or, at your option, any later version. It comes without any warranty. Programs that include it and are given to others have to be under a compatible license.
