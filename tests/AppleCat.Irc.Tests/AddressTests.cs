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

namespace AppleCat.Irc.Tests;

/// <summary>What happens when this computer loses the address that a connection comes from.</summary>
public sealed class AddressTests
{
    private static readonly IPAddress Six = IPAddress.Parse("2001:db8::5");

    [Theory]
    [InlineData("2001:db8::5", true)]
    [InlineData("192.0.2.5", false)]
    public async Task Connects_again_at_once_when_its_address_is_gone(string address, bool prefersIPv4)
    {
        await using var p = new Pretend { OwnAddress = IPAddress.Parse(address) };
        var has = true;
        p.Network.IsOwnAddress = _ => has;
        p.Network.Connect();
        Assert.Equal(AddressKind.Any, (await p.Arrive()).Options.AddressKind);

        has = false;
        p.Network.CheckNow();
        await p.Settle();
        await p.Pass(2);
        Assert.False(p.HasNewConnection);
        await p.Pass(2);
        var lost = await p.Next<DisconnectedEvent>();
        Assert.Equal((DisconnectReason.Lost, prefersIPv4), (lost.Reason, lost.LeavesIPv6));
        Assert.Equal(prefersIPv4 ? AddressKind.PreferIPv4 : AddressKind.Any, (await p.Accept()).Options.AddressKind);
    }

    [Fact]
    public async Task Stays_when_the_address_is_back_or_the_server_answers()
    {
        await using var p = new Pretend { OwnAddress = Six };
        var has = false;
        p.Network.IsOwnAddress = _ => has;
        p.Network.Connect();
        var server = await p.Arrive();
        p.Network.CheckNow();
        await p.Settle();
        await p.Pass(1);
        has = true;
        await p.Pass(4);
        Assert.False(server.IsClosed);

        has = false;
        p.Network.CheckNow();
        await p.Settle();
        await p.Pass(1);
        server.Send("PING :still here");
        await p.Settle();
        await p.Pass(5);
        Assert.False(server.IsClosed);
        Assert.False(p.HasNewConnection);
    }

    [Fact]
    public async Task Prefers_IPv4_after_IPv6_timed_out_and_not_when_a_server_hangs_up()
    {
        await using var p = new Pretend { OwnAddress = Six };
        p.Network.IsOwnAddress = _ => true;
        p.Network.Connect();
        (await p.Arrive()).Hang();
        var second = await p.AcceptLater();
        Assert.Equal(AddressKind.Any, second.Options.AddressKind);
        await second.Expect("USER");
        second.Send(":s CAP * LS :", ":s 001 me :Welcome me!u@h", ":s 005 me CHANTYPES=# :ok", ":s 376 me :End");
        await p.Settle();
        p.Network.CheckNow();
        await p.Settle();
        await p.Pass(12);
        Assert.Equal(AddressKind.PreferIPv4, (await p.AcceptLater()).Options.AddressKind);
    }

    [Fact]
    public async Task IPv4_is_tried_first_and_the_rest_after_it()
    {
        static TransportOptions To(int port) => new("localhost", port, false, null, null, [], false) { AddressKind = AddressKind.PreferIPv4 };
        var limit = TestContext.Current.CancellationToken;
        using (var four = new TcpListener(IPAddress.Loopback, 0))
        {
            four.Start();
            await using var transport = await new TcpTransportFactory().ConnectAsync(To(((IPEndPoint)four.LocalEndpoint).Port), limit);
            Assert.Equal(IPAddress.Loopback, transport.OwnAddress);
        }

        Assert.SkipUnless(Socket.OSSupportsIPv6, "No IPv6 here");
        using var six = new TcpListener(IPAddress.IPv6Loopback, 0);
        six.Start();
        await using var other = await new TcpTransportFactory().ConnectAsync(To(((IPEndPoint)six.LocalEndpoint).Port), limit);
        Assert.Equal(IPAddress.IPv6Loopback, other.OwnAddress);
    }

    [Fact]
    public void Knows_its_own_addresses()
    {
        Assert.True(TcpTransportFactory.IsOwn(IPAddress.Loopback));
        Assert.False(TcpTransportFactory.IsOwn(Six));
    }
}
