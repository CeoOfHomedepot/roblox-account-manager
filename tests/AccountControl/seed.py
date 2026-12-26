"""Writes a fresh data folder for one test: settings, accounts (made up, never signed in) and their Account Control switches.

usage: seed.py <folder> <member|team|team-relaunch|team-loose|team-noid|crowd> [Setting=value ...]   (settings go under [AccountControl], General.Setting=value under [General], WebServer.Setting=value under [WebServer])"""
import json, os, shutil, sys

folder, kind, extra = sys.argv[1], sys.argv[2], dict(a.split("=", 1) for a in sys.argv[3:])

for name in os.listdir(folder):
    if name.startswith("AccountData.json") or ".json.changes-" in name or name in ("AccountControlData.json", "AccountControlData.json.unreadable", "AccountControlLocks.json", "AccountControlShared.json", "AccountControlState.json", "AccountControlJobs.json", "Team.dat", "log.txt", "RAMSettings.ini", "ScriptSettings.json", "StatRules.json", "ids.json", "Hive.lua", "HiveDocs.html", "test_discord.txt"):
        os.remove(os.path.join(folder, name))
shutil.rmtree(os.path.join(folder, "Stat History"), ignore_errors=True)

# Launch ids of this run only, so two runs side by side (-Slot) never close each other's stand-ins
TRACKER = "9900" + os.environ.get("RAM_TEST_PORT", "5299").zfill(5)

relaunch = kind == "team-relaunch"  # the same team, with auto relaunch ticked for beta (shared) and gamma (not shared)

if kind in ("team", "team-relaunch", "team-loose", "team-noid"):
    # alpha and delta may use others; beta and epsilon are shared; gamma takes no part
    accounts = [
        {"Username": "alpha", "UserID": 101, "Group": "Mains"},
        {"Username": "beta", "UserID": 102, "Group": "Farmers", "Alias": "Bee", "Description": "gold farmer", "BrowserTrackerID": TRACKER + "001"},
        {"Username": "gamma", "UserID": 103, "Group": "Farmers", "BrowserTrackerID": TRACKER + "003"},
        {"Username": "delta", "UserID": 104, "Group": "Mains"},
        {"Username": "epsilon", "UserID": 105, "Group": "2 Farmers", "Alias": "Eps", "Description": "wood farmer", "BrowserTrackerID": TRACKER + "002"},
    ]
    control = [
        {"Username": "alpha", "CanUseOthers": True},
        {"Username": "beta", "Shared": True, "AutoRelaunch": relaunch, "PlaceId": 5, "RelaunchDelay": 1},
        {"Username": "gamma", "AutoRelaunch": relaunch, "PlaceId": 5, "RelaunchDelay": 1},
        {"Username": "delta", "CanUseOthers": True},
        {"Username": "epsilon", "Shared": True},
    ]
    if kind == "team-loose":
        accounts.append({"Username": "zeta", "UserID": 106, "Group": "Loose"})  # an account that is not in Account Control
    if kind == "team-noid":  # copied from a file that had no user ids
        accounts += [{"Username": "noid1", "Group": "Loose"}, {"Username": "noid2", "Group": "Loose"}]
        control += [{"Username": "noid1"}, {"Username": "noid2"}]
elif kind == "member":
    # the second PC of a team: may may use others, sue is shared, gus takes no part, and beta is also on the main PC
    accounts = [{"Username": "may", "UserID": 501, "Group": "Mains"},
                {"Username": "sue", "UserID": 502, "Group": "Laptop", "Alias": "Suzy", "Description": "gold farmer", "BrowserTrackerID": TRACKER + "001"},
                {"Username": "gus", "UserID": 503},
                {"Username": "beta", "UserID": 102, "BrowserTrackerID": TRACKER + "002"}]
    control = [{"Username": "may", "CanUseOthers": True}, {"Username": "sue", "Shared": True}, {"Username": "gus"}, {"Username": "beta", "Shared": True}]
else:
    # ten accounts that may use others, three shared farmers and one more shared account
    accounts = [{"Username": f"w{i}", "UserID": 200 + i, "Group": "Mains"} for i in range(1, 11)] \
        + [{"Username": f"f{i}", "UserID": 300 + i, "Group": "Farmers"} for i in range(1, 4)] \
        + [{"Username": "solo", "UserID": 400, "Group": "Other"}]
    control = [{"Username": f"w{i}", "CanUseOthers": True} for i in range(1, 11)] \
        + [{"Username": f"f{i}", "Shared": True} for i in range(1, 4)] + [{"Username": "solo", "Shared": True}]

settings = {"ConnectionSalt": "000102030405060708090a0b0c0d0e0f", "StartOnLaunch": "true", "HivePort": os.environ.get("RAM_TEST_PORT", "5299"), "LockGraceSeconds": "4", "LauncherDelayNumber": "1", "LaunchesPerMinute": "0"}
settings.update({k: v for k, v in extra.items() if not k.startswith(("General.", "WebServer."))})
web = {k[len("WebServer."):]: v for k, v in extra.items() if k.startswith("WebServer.")}
general = {k[len("General."):]: v for k, v in extra.items() if k.startswith("General.")}

with open(os.path.join(folder, "RAMSettings.ini"), "w", newline="\r\n") as ini:
    # No offer to clear Roblox's cache: that is the real one of this PC, and a test that presses "Clear" would take that button
    ini.write("[General]\nCacheWarning=false\nEnableMultiRbx=false\nHideRbxAlert=true\nAccountJoinDelay=0\n")
    ini.writelines(f"{k}={v}\n" for k, v in general.items())
    ini.write("[Developer]\nEnableWebServer=true\n[AccountControl]\n")
    ini.writelines(f"{k}={v}\n" for k, v in settings.items())
    ini.write(f"[WebServer]\nPassword=test pass 99\nWebServerPort={os.environ.get('RAM_TEST_WEB', '7999')}\nAllowLaunchAccount=true\nAllowGetAccounts=true\n")
    ini.writelines(f"{k}={v}\n" for k, v in web.items())

shutil.rmtree(os.path.join(folder, "Roblox Scripts"), ignore_errors=True)

if "Scripts" in extra:  # what test_library loads
    os.makedirs(os.path.join(folder, "Roblox Scripts"), exist_ok=True)
    for name, code in {"Adds": "local a, b = ...\nreturn a + b, Player.Name", "Breaks": "local x\nreturn x.y", "Mistake": "return return", "Tools": "return { Sell = function() return Player.Name .. ' sold' end }",
                       "Waits": "task.wait(0.2)\nlocal ok, sum = Hive:Load('Adds', 2, 3)\nreturn ..., nil, sum, nil, 'last'", "Fails Late": "task.wait(0.1)\nerror('late')", "Never Ends": "while true do print('on') warn('and on') Hive.Rounds = (Hive.Rounds or 0) + 1 task.wait(0.1) end",
                       "Too Large": "--" + "x" * 1024 * 1024}.items():
        open(os.path.join(folder, "Roblox Scripts", name + ".lua"), "w").write(code)

if "StatRules" in extra:  # what the tests test_35... start with
    os.makedirs(os.path.join(folder, "Roblox Scripts"), exist_ok=True)
    for name, says in {"Sell": "from the rule", "Flat": "Flat", "Still": "Still"}.items():
        open(os.path.join(folder, "Roblox Scripts", name + ".lua"), "w").write(f"print('{says}')")
    rules = {
        "1": [{"Stat": "Gold", "When": 0, "Value": "1000", "Then": 3, "Script": "Sell", "For": "a:101/"},
              {"Stat": "State", "When": 2, "Value": "stuck", "Then": 1, "For": "a:102/"},
              {"Stat": "Gold", "When": 0, "Value": "1", "Then": 1, "For": "*", "On": False},
              {"Stat": "Level", "When": 0, "Value": "0", "Then": 2, "For": "g:nobody"},
              {"Stat": "Gold", "When": 77, "Value": "1", "Then": 1}, "x", {"Stat": "", "When": 0}, {"When": {}}, None],
        "time": [{"Stat": "Gold", "When": 3, "Minutes": 3, "Then": 3, "Script": "Flat"},
                 {"Stat": "Area", "When": 4, "Minutes": 3, "Then": 3, "Script": "Still"}],
        "launching": [{"Stat": "Mood", "When": 2, "Value": "bad", "Then": 1}, {"Stat": "Gold", "When": 1, "Value": "10", "Then": 1}],
        "close": [{"Stat": "Level", "When": 0, "Value": "50", "Then": 2}],
        "hostile": [{"Stat": "State", "When": 2, "Value": "x", "Minutes": 10 ** 30, "Then": 0},
                    {"Stat": "State", "When": 2, "Value": "stuck", "Then": 1, "For": "a:102/"},
                    {"Stat": "Gold", "When": 0, "Value": "1000", "Then": 1, "For": "a:102/"},
                    {"Stat": "Gold", "When": 0, "Value": "1000", "Then": 3, "Script": "Sell", "For": "a:101/"},
                    {"Stat": "Gold", "When": 0, "Value": "1000", "Then": 0, "For": "a:103/"}],
    }
    json.dump(rules[extra["StatRules"]], open(os.path.join(folder, "StatRules.json"), "w"))

if "StatHistory" in extra:  # three days of gold for alpha and two for beta, and what a crash or a stranger may leave in the files
    import time
    os.makedirs(os.path.join(folder, "Stat History"), exist_ok=True)
    now, days = int(time.time()) // 600, {}
    for step in range(now - 3 * 144, now - 5):
        days.setdefault(time.strftime("%Y-%m-%d", time.gmtime(step * 600)), []).append(step)
    for day, steps in days.items():
        with open(os.path.join(folder, "Stat History", day + ".txt"), "w") as f:
            f.write('+1 {"Of":"101/","Name":"Gold"}\n+2 {"Of":"102/","Name":"Gold"}\n+3 {"Of":"101/","Name":"=1+1"}\n+4 {broken\n')
            for step in steps:
                f.write(f"{step} 1={(step - now + 432) * 100}" + (f" 2={(step - now + 432) * 10}" if step > now - 288 else "") + " 3=0.5 4=1 9=9 1=x .\n")
            f.write("junk\n\n99999999999 1=5 .\n" + f"{steps[-1] + 1} 1=77")  # the last one was cut off
    open(os.path.join(folder, "Stat History", "2020-01-01.txt"), "w").write("old")
    open(os.path.join(folder, "Stat History", "mine.txt"), "w").write("not ours")

if "ScriptSettings" in extra:  # what test_34_settings starts with
    values = {"*": {"At": 60, "Area": "Nowhere", "Gone": 1}, "g:Farmers": {"At": 70, "On": "yes"}, "a:102/": {"At": 8000}, "a:999/": None}
    json.dump({"Farm": {"List": [{"Name": "At", "Default": 1}], "Values": values}, "Broken": {"List": 5}, "Nothing": None, "Old": {"List": [{"Name": "x", "Default": True}], "Values": None}}, open(os.path.join(folder, "ScriptSettings.json"), "w"))

if "AutoExecute" in extra:  # what test_51 waits for
    control[2]["AutoExecute"] = 'print("hello")\nprint(2)'

json.dump(accounts, open(os.path.join(folder, "AccountData.json"), "w"))
json.dump(control, open(os.path.join(folder, "AccountControlData.json"), "w"))
if "Damaged" in extra:  # test_53: cut off in the middle
    open(os.path.join(folder, "AccountControlData.json"), "w").write('[{"Username":"alpha","AutoExe')
json.dump({a["Username"]: a.get("UserID", 1) for a in accounts}, open(os.path.join(folder, "ids.json"), "w"))
