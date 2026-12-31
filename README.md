# Network Tank Arena

## Feature Summary

This is an extension of the provided **Network Tank Arena** starter project in Unity. The starter already had a working two-player localhost sandbox with movement, aiming, and projectiles hitting a persistent test target, but no actual win/death loop or pickups. Since that didn't feel much like a game yet, I extended it into a simple endless combat loop:
- **One shot eliminations & 3 second respawning**
- **Shield pickups** that grant a tank a shield that absorbs one shot
- **Shared scoreboard** in the top-right corner showing scores and tank states like `[SHIELD]` or `[RESPAWNING]`
- **Client-side turret yaw smoothing**

## How to Run and Test

Open `Assets/Scenes/SampleScene.unity` and run it with **Multiplayer Play Mode** (Main Editor + one Additional Editor Instance). Press **Start Host** in one window and **Start Client (localhost)** in the other. Use **WASD** to move, the **mouse** to aim, and **left click** to shoot. Drive over the pickup to get a shield, and shoot the other tank to break its shield or eliminate it for a point

## What I Implemented / Changed

The core connection flow, movement intent RPCs, fire requests, and projectiles came from the starter. On top of that, I added:
- `NetworkShieldPickup.cs` for a stationary, shield pickup that respawns every x seconds
- `IDamageable` on `NetworkTankController.cs` for one shot eliminations, shield damage blocking, a 3 second server respawn, dead-state input/collision disabling, and client-side turret yaw smoothing
- A top-right scoreboard in `NetworkMatchState.cs` reading from a static `ActiveTanks` list
- Shield pickup prefab validation and server-side spawning in `LocalNetworkSession.cs`

## Client/Server, Authority and Replication Decisions

All gameplay outcomes (hits, shield breaks, pickups, scores, death, and respawns) run strictly on the server (`IsServer`). Persistent states like `_hasShield`, `_isDead`, `_score`, `_isAvailable`, and `_turretYaw` are server-write `NetworkVariable`s instead of RPCs, so clients can't cheat them and dropped packets or late-joining clients still get the right state. I also left `NetworkTransform` off the shield pickup since it never moves

## Network Conditions Used for Testing

I tested using **Multiplayer Tools Network Simulator** on **Host only**:
- **CleanLocalHost** (`0 ms` delay, `0 ms` jitter, `0%` loss): instant response on Host, everything stays synced on both windows
- **LatencyPlusJitter** (`100 ms` delay, `50 ms` jitter, `0%` loss): turret rotation looked stepped on the Client with smoothing off, and much smoother with it on
- **CombinedImpairment** (`100 ms` delay, `50 ms` jitter, `5%` loss): roughly ~200 ms RTT for the Client. Pickups and hits feel slightly delayed, but there were no double-pickups or desynced scores

## Networking / Synchronization Problem

Two issues came up during testing. First, `NetworkManager.ConnectedClients` is server-only, so the Client couldn't use it to draw both players' scores; I solved that by tracking spawned tanks in a static `NetworkTankController.ActiveTanks` list updated in `OnNetworkSpawn` / `OnNetworkDespawn`. Secondly, the Client's turret still looked slightly stepped on the Host even at 0 ms delay because `inputSendRate` is `20 Hz` (every 50 ms) while Unity renders faster than that, which I ended up increasing to `40 Hz`

## Networking Improvement / Optimization

In the starter, `turretYaw` was applied directly on clients with no interpolation, which looked choppy under latency and jitter. I added frame rate-independent exponential `Mathf.LerpAngle` smoothing on remote clients (`!IsServer`)

## Known Limitations & Trade-offs

The turret yaw smoothing only runs on remote clients (`!IsServer`), bumping `inputSendRate` to `40 Hz` increases upstream RPC traffic compared to `20 Hz`, and scores reset if a player disconnects and rejoins.
