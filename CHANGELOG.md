# Changelog

What programs using the library would notice, in the style of [Keep a Changelog](https://keepachangelog.com/en/1.1.0/). Versions follow [Semantic Versioning](https://semver.org).

## [0.1.0] Unreleased

### Fixed

- After a connection over IPv6 timed out, or this computer lost the address it came from, the next ones try IPv4 first. Some networks take IPv6 addresses away every few minutes. `CheckNow` connects again within 3 seconds when the address is gone, in place of waiting 10 for an answer.
- `OwnAddress` is an IPv4 address when the connection is one.
- When the network behind a bouncer bans the bouncer, the connection to the bouncer stays.
- A link that breaks every few minutes is retried more slowly each time, until a connection lasts 10 minutes.
- `CheckNow` no longer cuts short the wait after a server said that we come back too often.
- Channels added with `UpdateSettings` are joined at once, and no more in one line than the server takes.
- Channels and their keys stay with the network they are for: after the settings change to another server, only the channels in them are joined there. Commands with a new password wait for the connection that they are for, and never go over the old one without encryption.
- A connection that can't be written to any more is over after 3 seconds, however much still comes.
- Uploads go by the hosts that are trusted now, and use the login that the server last took.
- People who come and go while a channel's list of names arrives are in it as they are then. Old messages from the history no longer change our own address, which decides how long a message can be.
- Older messages: a page with nothing new in it no longer counts as the end, and `IrcEvent.IsAside` marks what was only sent along, such as a later reaction.
- `/cap off` stays off when the server offers something else, one impossible name means that nothing is asked for, and `sts` is refused.
- A ban on a domain never fits everyone for a host that is only a number, nor a whole network whose own name is in its hidden hosts.
- A line in an older encoding keeps its last letters. Lengths of user names and lists of friends are counted in bytes.
- Direct transfers: a file of unknown size may be exactly as big as allowed, and an answer keeps the way of sending that was offered.
- soju is only asked to tell about its own settings (metadata). It refused all others, once for each and with an error, on every connection. Such refusals of what we ask by ourselves are quiet on other servers too.
- A ban on a domain never fits a whole country (`*.com.au`, `*.me.uk`), everyone with a home connection's name (`*.duckdns.org`) or everyone with a hidden host (`*.users.undernet.org`). Hidden IPv6 addresses are banned by their network.
- A long encrypted message in a network that sends in an old encoding isn't cut any more: its length is counted in UTF-8, which is what is encrypted. A changed encoding for sending counts from the next connection on for all of a message.
- After two people had one nick, a nick that is only a number from the server isn't kept as the wanted one.
- A login that we began ourselves and that is never answered doesn't stop later ones.
- "No such nick" for a question about someone you were typing to is told.
- The key in `MODE #a k key` without a plus is hidden, and so are passwords told to `x` and `q` in small letters, and those of `GROUP`, `DROP`, `PASS` and `NEWPASS`.
- After being kicked, ZNC is asked for what was said since then, and not for everything.
- Lists of who is in a channel are only left out and asked for from soju. On ordinary servers that was slower.
- A server can't fill the memory by letting people without end join.
- Direct connections work where the system has IPv6 turned off.
- A message whose time is long before IRC, such as the year 1, has the time it came instead. Programs could fail on it.

### Added

- Friends who go away or come back are noticed on servers that don't tell of it: whoever is online is asked about with WHOIS, one at a time (`NetworkSettings.AskAboutFriendsEvery`). `CheckFriendsEvery` is how often to ask who is online where the server can't tell.
- The account of someone who joins is asked for on servers with WHOX that don't say it (`MostAccountsToAsk`). `UserChangedEvent.IsLookedUp` marks what came of that.
- Who is in a channel is asked for through ZNC too. Its route_replies module keeps the answers from the user's other programs.
- `BanKind.Normal` bans a user name at a provider, and `BanKind.Custom` any `BanParts` together.
- `NetworkSettings.MostToAskAbout` is how large a channel can be for the details of its people to be asked for, 1000 at first in place of 300.
- `IrcNetwork.Connect` takes the server to begin with, and `ServerIndex` tells which one is used.
- `ServerAddress` can have a password, a kind of address and a local address of its own.
- `NetworkSettings.SplitMarks` puts a mark where a message too long for one line is broken: at the end of one part, the start of the next, or both.
- `ServerRules.NetworkIcon` is the address of the picture that a network has for itself.
- `AddressKind.PreferIPv4` and `PreferIPv6` take the other kind when that one doesn't work.
- `FallsBackToIPv4` can be turned off, and `DisconnectedEvent.LeavesIPv6` tells when a network goes over to IPv4.
- `Rejoins` chooses which channels are joined after a lost connection: all, those in the settings, or none.
- `ConnectTimeout`, `PingEvery`, `PingTimeout`, `LongestReconnectDelay` and `ReconnectTries`.
- `IrcNetwork.SimulateAsync` takes a line as if the server had sent it, for trying things out.
- `IrcEvent.Tags`: the details that the server sent with a line, for programs that understand more of them.
- `ServerReplyEvent.Parameters`: a command that the library doesn't know, with everything in it.
- `NetworkSettings.WantsCapability`: which other extensions of the server to use.
- `NetworkSettings.FreshSecrets`: a new password before every connection, for servers whose passwords don't last. `SignInNeededException` ends the tries until the user signs in.
- `MessageEvent.SenderRoles` and `Note`, for a program to fill in.
- `BouncerReturnedEvent` tells that the bouncer reached its network again, and `MessageEvent.LogEvent` what a notice to server operators is about, where the server says (`unrealircd.org/json-log`).
- `IrcNetwork.ServerTime` is what time it is for the server, to compare the times of messages with.
- `IrcNetwork.Traffic`: how many lines and bytes were received and sent.
- `CapabilitiesChangedEvent` tells all that the server offers, refused and took back, also of what nobody wants, and `IrcNetwork.RequestCapabilitiesAsync` asks for some by hand.
- `CapabilitiesChangedEvent.KeepsProfiles`: whether people can say something about themselves on this server.
- `CertificateRefusedException.CanBeAccepted`: false when accepting it wouldn't help, because the server promised a valid one.
- `LineRedactor.IsKnownService`: whether someone is one of a network's services, and not only named like one.
- Colors and styles that terminals use (ANSI) in `FormattedText`. Their codes no longer come out as text.
- `ChallengeAuth`: proving a password to QuakeNet's Q without sending it.
- Typing on BitlBee, which has a way of its own for it.
- `IrcNetwork.SendTagAsync` and `ClientTagEvent`: tags that programs send each other.
- `ServerSupportEvent`: the lines in which a server says what it supports. `ListedChannelEvent.Modes`: a channel's modes in the channel list.
- `NetworkSettings.ReconnectDelay`: how long to wait before the first try to connect again.
- Conversations straight between two people (`DccChat`), and encryption for them and for files (`DccConnection.SecureAsync`, for SCHAT and SSEND).
- A network that a bouncer is connected to has no error, whatever the bouncer said of an earlier attempt.
- Accepted certificates can be told by their SHA-512 fingerprints too, and a refused one says exactly what is wrong with it, such as when it expired.
- `UserInfo.Away`: why someone is away and since when (`AwayInfo`), also in `AwayReplyEvent`.
- A nick that the user took is the one to come back with after a lost connection.
- Friends past the number that the server watches for are asked about instead.
- Limits on what a server can make us keep, and a server that never answers is given up after five minutes.
- Several servers for a network, tried in turn (`OtherServers`), which kind of address to use and which of this computer's own (`AddressKind`, `LocalAddress`), a wait before the commands and joining (`ArrivalDelay`), and extensions to leave alone (`UnwantedCapabilities`).
- Logging in by one chosen method (`LoginDetails.Method`), with a key (`Sign`, for ECDSA-NIST256P-CHALLENGE), and to soju with a certificate (`BouncerLogin.UseClientCertificate`).
- Which networks of soju are turned off (`ListSojuStatusAsync`).
- `MessageEvent.IsFromServerOperator`, the server's rules before it lets us in, channels joined without a list of who is there, and the older way of taking a reaction back.
- `IrcNetwork.MeasureLag`.
- Networks that share a server can connect to it one after the other (`ConnectionTurns`).
- `UserInfo.IsBot` and `IsOperator`: who is a bot or a server operator, from WHO, WHOIS and message tags.
- Masks for bans by host, nick, user, domain or account (`ServerRules.BanMask`), how a server quiets people (`QuietFor`), and more of its limits: `ModesPerLine`, `KickLength`, `AwayLength`, `TargetLimit`, `ChannelLimit`, `ListFilters`, `BotMode` and its special kinds of ban.
- Reading `irc:` links (`IrcLink`), channel names as people type them (`ServerRules.ReadChannelName`), and who a bridge speaks for (`RelayedText`).
- Hiding only the password in what was said to a service (`LineRedactor.RedactMessage`), and telling whether a line holds one (`HasSecret`).
- A channel's key as it changes (`ChannelKeyChangedEvent`). It is used for the next join.
- Which channel sent us to which other one (`ChannelForwardedEvent`).
- A channel that lets in only those with an account is tried once more after logging in.
- Client certificates that soju takes as a login, and read positions on older versions of soju.
- `JoinedEvent.IsNetjoin`, `MessageQueuedEvent.OnlyFor`, and `ServerReplyEvent.Source` for an operator's WALLOPS and the like. The text of those is now in `Text`.
- `DccListener.AcceptAsync` can wait for one address and turn others away.
- Login services that are away, or never answer, count as `LoginFailure.Unavailable`, and connecting is tried again. An optional login that goes wrong no longer keeps us from getting in.
- A refused nick isn't taken later, when it becomes free.
- History before a time loses nothing from the same second and always comes to an end, and a late answer isn't taken for that to the next request.
- An answer to WHOWAS isn't taken for a whois, and people whom the server has no room to watch for are asked about instead.
- On a connection without encryption, the server's password waits until the server doesn't name a secure port.
- A password goes with an uploaded file only over HTTPS or to this computer.
- Limits on what a hostile server can make us keep: batches inside batches, long lists, and more lines than the program reads.
- Channel keys in MODE and in a channel's modes are hidden from logs.
- CTCP replies with texts of the user's own (`CtcpReply` and `CtcpReplies`), in place of one for VERSION.
- Files that go straight between people (DCC): reading and writing the messages, listening, connecting through a proxy, sending, receiving and going on where it stopped.
- Logging in on a connection that is there already.
- The networks that ZNC has.
- How far ZNC played, to go on from there after the program was closed.
- Steadier in odd cases: a computer that was asleep or has a wrong clock, servers whose names have no dot, services that change our nick, lines cut inside a character, refusals of one message among several, and ircu's way of changing addresses.
- Joining waits up to ten seconds for NickServ and the like to let us in, when a command on connecting logs in there.
- PLAIN is tried once when a server refuses SCRAM and offers both, over TLS only.
- Read positions go out every few seconds, only the newest, and also after reading while disconnected.
- A license: the GNU General Public License, version 3 or later.
- Who passed on a message from another chat (draft/relaymsg).
- Sending files to where the server keeps them (FILEHOST), with the password only for the server's own host or one that was allowed.
- Facts that servers keep about channels and people (metadata), such as soju's muted and pinned conversations.
- How much of ZNC's playback to get, asking for it again, and having ZNC forget it.
- A place for a cipher that encrypts and reads what is said in some conversations.
- Adding, changing and removing soju's networks, and detaching channels on both bouncers. ZNC is asked for what was said in a channel when it is attached again.
- Staying away after a lost connection.
- Asking how far a private chat was read on other devices.
- Lists of bans, exceptions, invitation exceptions and quiets, each as one event.
- News of friends' away state and account outside shared channels, on servers with extended-monitor.
- Connecting with TLS, client certificates, SOCKS5 and HTTP proxies, strict transport security, and reconnecting.
- Logging in with SCRAM, PLAIN or a certificate.
- Channels, people, messages, formatting, whois, and the server's own rules for names and modes.
- Following each sent message until it is confirmed or refused, with flood control.
- ZNC and soju, including missed messages and a bouncer's list of networks.
- Server history and search.
- Replies, reactions, typing, deleting, read position, long messages, channel renames, and watching for friends.

### Fixed

- A symbol that an old encoding doesn't have, such as ◙ in KOI8-R, can't end a line anymore and make a command of the rest.
- Messages that a dead connection took, on servers without `echo-message`, end as a `SendFailedEvent` that says they may have arrived, not as sent.
- Hiding secrets takes no longer for a line that was made to take long. AUTHSERV logins and every password of a bouncer's network are hidden too.
- After a bouncer is back at its network, it is asked again who is in the channels. One WHOIS end for several nicks ends all of them.
- A message that arrived isn't taken for the one that a later "No such nick" is about.
- `Connect` after disposing opens nothing.
