# Changelog

What programs using the library would notice, in the style of [Keep a Changelog](https://keepachangelog.com/en/1.1.0/). Versions follow [Semantic Versioning](https://semver.org).

## [0.1.0] Unreleased

### Added

- Connecting with TLS, client certificates, SOCKS5 and HTTP proxies, strict transport security, and reconnecting.
- Logging in with SCRAM, PLAIN or a certificate.
- Channels, people, messages, formatting, whois, and the server's own rules for names and modes.
- Following each sent message until it is confirmed or refused, with flood control.
- ZNC and soju, including missed messages and a bouncer's list of networks.
- Adding, changing and removing soju's networks, and detaching channels on both bouncers. ZNC is asked for what was said in a channel when it is attached again.
- Staying away after a lost connection.
- Asking how far a private chat was read on other devices.
- Lists of bans, exceptions, invitation exceptions and quiets, each as one event.
- News of friends' away state and account outside shared channels, on servers with extended-monitor.
- Server history and search.
- Replies, reactions, typing, deleting, read position, long messages, channel renames, and watching for friends.
