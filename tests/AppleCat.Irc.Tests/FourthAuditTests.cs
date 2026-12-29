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

/// <summary>What the audit of December 28, 2026 found.</summary>
public sealed class FourthAuditTests
{
    private static CancellationToken Stop => TestContext.Current.CancellationToken;

    // ---- Channels that need an account.

    [Theory]
    [InlineData("forget")]
    [InlineData("part")]
    [InlineData("part before the refusal")]
    [InlineData("join")]
    public async Task A_channel_that_is_not_wanted_any_more_is_not_joined_after_logging_in(string how)
    {
        await using var p = new Pretend(Pretend.Settings("#Cats[1]", "#dogs"));
        p.Network.Connect();
        var server = await p.Arrive();
        await server.Expect("JOIN");
        if (how == "part before the refusal")
        {
            await p.Network.PartAsync("#cats{1}");
        }

        server.Send(":s 477 me #Cats[1] :Log in", ":s 477 me #dogs :Log in");
        await p.Next<JoinFailedEvent>(e => e.Channel == "#dogs");
        switch (how)
        {
            case "forget":
                p.Network.Forget("#cats{1}");
                break;
            case "part":
                await p.Network.PartAsync("#cats{1}");
                break;
            case "join":
                server.Send(":me!u@h JOIN #cats{1}");
                await p.Next<JoinedEvent>();
                break;
        }

        await p.Settle();
        server.Send(":s 900 me me!u@h acc :In");
        Assert.Equal("JOIN #dogs", await server.Expect("JOIN"));
    }
}
