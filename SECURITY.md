# Security policy

## Supported versions

Only the [latest release](https://github.com/egrisdev/ConsoleCowboy/releases/latest) gets security fixes. Please check that a problem still happens there before reporting it.

## Reporting a vulnerability

Please do **not** open a public issue for a security problem.

Report it privately instead: on this repository, open the **Security** tab and choose **Report a vulnerability** ([direct link](https://github.com/egrisdev/ConsoleCowboy/security/advisories/new)). Only the maintainers can see the report.

It helps to include:

- the Console Cowboy version and your Windows version,
- what kind of connection is involved (SSH, Remote Desktop, server console, web app),
- the steps to reproduce it, and what an attacker could gain.

Leave out real passwords, keys, host names and addresses.

## What to expect

Console Cowboy is a free project maintained in spare time, so there is no guaranteed response time. Reports are read, and confirmed problems are fixed in a new release and credited in its notes unless you ask not to be named.

## Keeping components patched

The installer contains the .NET runtime, NuGet packages and xterm.js, so a fix in one of them reaches you with a new release.

- **Daily check**: the [Security check](https://github.com/egrisdev/ConsoleCowboy/actions/workflows/security-check.yml) workflow unpacks the latest released installer and one built from the current code. In both it looks up the .NET runtime, the NuGet packages, xterm.js and the WiX toolset that made the installer, using the [OSV](https://osv.dev) database and Microsoft's .NET release list. It fails when one of them has a known vulnerability or the .NET version is out of support.
- **Updates**: Dependabot looks for new versions of the NuGet packages, WiX, the GitHub Actions and the test server every week, and skips versions less than a week old. Minor and patch versions are merged when the tests pass; a person decides on major versions. Every build takes the newest .NET 10 runtime. xterm.js is updated by hand.

## Scope

In scope: anything that lets someone read saved passwords or keys, get past host-key or certificate checks, run code on the PC, or reach a server the user did not choose.

Out of scope: malware or another person already running programs as the signed-in Windows user (see [Password security](README.md#password-security)), and vulnerabilities in the servers and devices Console Cowboy connects to.
