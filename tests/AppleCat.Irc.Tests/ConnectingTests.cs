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

using System.Net;
using System.Net.Sockets;
using AppleCat.Irc.Net;
using AppleCat.Irc.Session;

namespace AppleCat.Irc.Tests;

/// <summary>What can be chosen about connecting.</summary>
public sealed class ConnectingTests
{
    [Theory]
    [InlineData(RejoinKind.All, "JOIN #a,#c")]
    [InlineData(RejoinKind.Saved, "JOIN #a")]
    [InlineData(RejoinKind.None, null)]
    public async Task Joins_the_channels_that_are_wanted_after_a_loss(RejoinKind rejoins, string? line)
    {
        await using var p = new Pretend(new NetworkSettings { Host = "irc.test", Nick = "me", Rejoins = rejoins, Channels = [new("#a"), new("#b")] });
        p.Network.Connect();
        var server = await p.Arrive();
        Assert.Equal("JOIN #a,#b", await server.Expect("JOIN"));
        await p.Network.JoinAsync("#c");
        await server.Expect("JOIN");
        server.Send(":me!u@h JOIN #a", ":me!u@h JOIN #b", ":me!u@h JOIN #c", ":me!u@h PART #b");
        await p.Next<PartedEvent>();
        server.Hang();
        await p.Next<DisconnectedEvent>();
        await p.Pass(7);
        server = await p.Arrive();
        await p.Settle();
        Assert.Equal(line, server.Transcript.FirstOrDefault(l => l.StartsWith("JOIN", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Gives_up_after_so_many_tries()
    {
        await using var p = new Pretend(new NetworkSettings { Host = "irc.test", Nick = "me", ReconnectTries = 2 });
        p.Network.Connect();
        var server = await p.Arrive();
        p.Refusals.Enqueue(new IOException("no"));
        p.Refusals.Enqueue(new IOException("no"));
        server.Hang();
        Assert.NotNull((await p.Next<DisconnectedEvent>()).RetryIn);
        await p.Pass(7);
        Assert.NotNull((await p.Next<DisconnectedEvent>()).RetryIn);
        await p.Pass(13);
        Assert.Null((await p.Next<DisconnectedEvent>()).RetryIn);
        await p.Pass(100);
        Assert.Equal((ConnectionState.Disconnected, false), (p.Network.State, p.HasNewConnection));

        // The user starts it over.
        p.Network.Connect();
        await p.Arrive();
    }

    [Fact]
    public async Task Waits_no_longer_than_it_may()
    {
        await using var p = new Pretend(new NetworkSettings { Host = "irc.test", Nick = "me", ReconnectDelay = TimeSpan.FromSeconds(5), LongestReconnectDelay = TimeSpan.FromSeconds(10) });
        for (var i = 0; i < 5; i++)
        {
            p.Refusals.Enqueue(new IOException("no"));
        }

        p.Network.Connect();
        for (var i = 0; i < 5; i++)
        {
            var wait = (await p.Next<DisconnectedEvent>()).RetryIn!.Value.TotalSeconds;
            Assert.InRange(wait, i == 0 ? 4 : 8, i == 0 ? 6 : 12);
            await p.Pass(13);
        }
    }

    [Fact]
    public async Task Asks_as_often_and_waits_as_long_as_chosen()
    {
        await using var p = new Pretend(new NetworkSettings { Host = "irc.test", Nick = "me", PingEvery = TimeSpan.FromSeconds(20), PingTimeout = TimeSpan.FromSeconds(5) });
        p.Network.Connect();
        var server = await p.Arrive();
        await p.Pass(15);
        Assert.DoesNotContain(server.Transcript, l => l.StartsWith("PING", StringComparison.Ordinal));
        await p.Pass(11);
        Assert.Contains(server.Transcript, l => l.StartsWith("PING", StringComparison.Ordinal));
        await p.Pass(6);
        Assert.Equal(DisconnectReason.TimedOut, (await p.Next<DisconnectedEvent>()).Reason);
    }

    [Theory]
    [InlineData(AddressKind.Any, true, AddressKind.PreferIPv4)]
    [InlineData(AddressKind.PreferIPv6, true, AddressKind.PreferIPv4)]
    [InlineData(AddressKind.IPv6, true, AddressKind.IPv6)]
    [InlineData(AddressKind.Any, false, AddressKind.Any)]
    public async Task Falls_back_to_IPv4_only_when_it_may(AddressKind kind, bool falls, AddressKind then)
    {
        await using var p = new Pretend(new NetworkSettings { Host = "irc.test", Nick = "me", AddressKind = kind, FallsBackToIPv4 = falls }) { OwnAddress = IPAddress.Parse("2001:db8::5") };
        p.Network.IsOwnAddress = _ => false;
        p.Network.Connect();
        var server = await p.Arrive();
        Assert.Equal(kind, server.Options.AddressKind);
        server.Hang();
        Assert.Equal(then == AddressKind.PreferIPv4, (await p.Next<DisconnectedEvent>()).LeavesIPv6);
        var next = await p.AcceptLater();
        Assert.Equal(then, next.Options.AddressKind);

        // It is told once only.
        next.Hang();
        Assert.False((await p.Next<DisconnectedEvent>()).LeavesIPv6);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_the_server_promised_counts_from_the_end_of_the_connection(bool isByUser)
    {
        var promises = new MemorySecurePromiseStore();
        await using var p = new Pretend(new NetworkSettings { Host = "irc.test", Nick = "me", PingEvery = TimeSpan.FromDays(1) }, promises);
        p.Network.Connect();
        var server = await p.Arrive("sts=duration=60");
        Assert.Equal(p.Clock.GetUtcNow() + TimeSpan.FromMinutes(1), promises.Find("irc.test")!.ExpiresAt);
        await p.Pass(120);
        var leaving = isByUser ? p.Network.DisconnectAsync("Bye") : Task.CompletedTask;
        if (isByUser)
        {
            await server.Expect("QUIT");
        }

        server.Hang();
        await p.Next<DisconnectedEvent>();
        await leaving;
        Assert.InRange(promises.Find("irc.test")!.ExpiresAt - p.Clock.GetUtcNow(), TimeSpan.FromSeconds(50), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task IPv6_is_tried_first_when_it_is_preferred()
    {
        Assert.SkipUnless(Socket.OSSupportsIPv6, "No IPv6 here");
        using var both = new TcpListener(IPAddress.IPv6Any, 0);
        both.Server.DualMode = true;
        both.Start();
        foreach (var (kind, address) in new[] { (AddressKind.PreferIPv6, IPAddress.IPv6Loopback), (AddressKind.PreferIPv4, IPAddress.Loopback) })
        {
            var to = new TransportOptions("localhost", ((IPEndPoint)both.LocalEndpoint).Port, false, null, null, [], false) { AddressKind = kind };
            await using var transport = await new TcpTransportFactory().ConnectAsync(to, TestContext.Current.CancellationToken);
            Assert.Equal(address, transport.OwnAddress);
        }
    }
}
