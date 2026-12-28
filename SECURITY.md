# Security

## Report a problem

Please report security problems privately, not in a public issue or on Discord.

**[Report a vulnerability](https://github.com/CeoOfHomedepot/roblox-account-manager/security/advisories/new)** (you need a GitHub account). Only the maintainer can see the report.

Tell us:

- what somebody could do with it,
- the steps to make it happen,
- the app's version, which is under **Settings > General > Updates**.

**Never send a cookie, a password, your `AccountData.json`, or a backup together with its password.** We don't need them. Use a test account, and take usernames out of logs and pictures.

This is a small project, so there is no reward and no promised answer time. Please give us a chance to release a fix before you publish the details.

## Which versions get fixes

Only the [latest release](https://github.com/CeoOfHomedepot/roblox-account-manager/releases/latest). The app updates itself unless you turned that off.

## What to report

For example:

- a way to get at cookies, passwords or the account file that the [README](README.md#is-it-safe) says is not possible,
- a way around the app password while the app is closed,
- a website or another device that can control the app, the local web server, Account Control or phone control without permission,
- an update that installs without this project's signature,
- a problem in the server the app connects to. Please don't test it with heavy traffic or with other people's data.

These are known limits, not vulnerabilities:

- A harmful program that runs under your own Windows user can reach accounts while the app is open and unlocked, or at any time without an app password. With one, it can still replace the app or change its settings and wait for you to unlock it.
- An account export is not encrypted.
- Anything you allowed yourself, such as letting the local web server give out cookies.

Problems in Roblox itself belong with [Roblox](https://hackerone.com/roblox).

## Check your download

See [Check that your download is real](README.md#check-that-your-download-is-real).
