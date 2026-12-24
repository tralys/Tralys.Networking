# Security

## Reporting

Report a vulnerability in private, on this repository's **Security** tab under **Report a vulnerability**. Do not open an issue for it.

Say what an attacker needs, what they gain, and how to repeat it. Best is a failing test on the simulated network of `Tralys.Networking.Testing`, with its seed, or the list of packets.

## What counts

[The threat model](https://github.com/tralys/Tralys.Networking/blob/master/docs/threat-model.md) says who may attack a session and what is meant to stop them. Anything it says is stopped, and is not, counts. So does anything that lets one client end, slow or read another's session, or makes the server hold memory without a limit.

What it lists as not stopped is known: a flooded network link, someone on the path who drops everything, and a client that lies in what it sends.

## Versions

Only the newest release gets fixes. Nobody outside the project has reviewed the protocol or the code yet.
