# Account Control tests

These start a Debug build of the app on its own data folder (`.run\app`, made-up accounts, ports 5299 and 7999) and talk
to it the way Roblox clients running Nexus.lua do: over the websocket, and through the web server. A real install and
its accounts are never touched. The app is a window, so it shows up while a test runs, and so do its message boxes for a
moment (the runner presses OK on them).

```powershell
.\run-tests.ps1               # everything, about five minutes
.\run-tests.ps1 -Only queue   # the files whose name contains "queue"
```

Needs Python 3.10 or newer with `pip install websockets pillow`.

What they cannot check: a real Roblox launch and join (the accounts are not signed in; a Debug-only switch,
`RAM_TEST_FAKE_LAUNCH`, decides how launches end), and Nexus.lua itself, which only runs inside an executor.

The first lines of each `test_*.py` say what it needs: `# seed:` the accounts and settings (see `seed.py`),
`# launch:` how launches end (`1` work, `fail`, `flaky` first one per account fails, `joinsoff` and `nofollow` work but nobody can be followed), `# phases:` how many times the app
is started on the same data (the restart test), `# signed-in` lets the web server act on the made-up accounts, `# minute:` how many milliseconds a minute of the Stats tab's rules takes.
