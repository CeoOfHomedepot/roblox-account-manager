# seed: team-loose
# launch: 1
# script: test_09_scripts.lua
"""The app's own scripts (Scripts tab): listing accounts, launching, waiting for connections, and Stop."""
import asyncio

from lib import *


def line(tag):
    """The rest of the output line that starts with this tag (its values are separated by tabs)."""
    for each in script_output():
        text = each.split("] ", 1)[-1] if each.startswith("[") else each
        if text == tag or text.startswith(tag + "\t"):
            return text[len(tag) + 1:].split("\t") if len(text) > len(tag) else []
    return None


async def reached(tag, seconds=20):
    return await until(lambda: asyncio.sleep(0, result=line(tag) is not None), seconds, 0.1) is not None


async def main():
    check("the script reaches its first wait", await reached("PHASE connect"), script_output())

    check("GetAccounts() lists every account, in order", line("all") == ["alpha,beta,gamma,delta,epsilon,zeta"], line("all"))
    check("a group fits with or without its ordering number", line("group") == ["beta,gamma,epsilon"], line("group"))
    check("filters ignore case and must all fit", line("group-case") == ["beta"], line("group-case"))
    check("a plain name fits an alias or a group", line("name") == ["beta", "alpha,delta"], line("name"))
    check("Match looks inside the description", line("match") == ["epsilon"], line("match"))
    check("accounts outside Account Control can be picked out", line("control") == ["zeta"], line("control"))
    check("no fit gives an empty list", line("none") == ["0"], line("none"))
    check("Exclude with a name leaves out that group", line("ex-name") == ["beta,gamma,epsilon,zeta"], line("ex-name"))
    check("Exclude works next to other filters", line("ex-group") == ["gamma,epsilon"], line("ex-group"))
    check("a table in Exclude leaves out an account that fits any of it", line("ex-any") == ["beta,gamma,zeta"], line("ex-any"))
    check("a list in Exclude takes names and whole filters", line("ex-list") == ["alpha,gamma,delta,epsilon"], line("ex-list"))
    check("Exclude takes an account", line("ex-account") == ["beta,epsilon"], line("ex-account"))
    check("filters take lists of names and accounts", line("ex-listvals") == ["delta"], line("ex-listvals"))
    check("a list of descriptions fits any of them", line("ex-desc") == ["beta,epsilon"], line("ex-desc"))
    check("Exclude takes true/false filters", line("ex-flag") == ["zeta"], line("ex-flag"))
    check("Exclude mixing a list and filters is an error", line("ex-mixed")[0] == "false", line("ex-mixed"))
    check("so is an Exclude inside an Exclude", line("ex-nested")[0] == "false", line("ex-nested"))
    check("and a misspelt filter in Exclude, which it names", line("ex-bad")[0] == "false" and "Grup" in line("ex-bad")[1], line("ex-bad"))
    check("and an empty list", line("ex-emptylist")[0] == "false", line("ex-emptylist"))
    bad = line("badfilter")
    check("a misspelt filter is an error that names it", bad[0] == "false" and "Grup" in bad[1], bad)
    check("so is a filter of the wrong kind", line("badtype")[0] == "false", line("badtype"))
    check("GetAccount finds by username in any case, gives nil otherwise, and accounts print as their name",
          line("one") == ["alpha", "nil", "beta", "Bee", "102"], line("one"))
    check("scripts get no file, loading or coroutine functions", line("env") == ["nil", "nil", "nil", "nil", "nil", "nil", "function"], line("env"))

    check("nor anything else that reaches the PC or cannot be interrupted", line("env2") == ["nil"] * 12, line("env2"))
    check("table.sort sorts, with and without a function, and refuses a mixed list", line("sort")[:3] == ["1235789", "dcba", "false"], line("sort"))
    check("string.gsub works with text and with a function", line("gsub") == ["hell0 w0rld", "a<1>b<22>c", "v=k, y=x", "ABC"], line("gsub"))
    check("a sort whose function fails leaves the list as it was", line("sort-fail")[0] == "false" and line("sort-fail")[-1] == "43218765", line("sort-fail"))
    check("unpack works but refuses a huge count", line("unpack")[:3] == ["3", "2", "false"], line("unpack"))
    check("gsub with a function honours anchors and limits, and refuses a table as the replacement", line("gsub-edge")[:3] == ["Xaa", "XXa", "false"], line("gsub-edge"))
    check("string.rep works but refuses a huge result", line("rep")[:2] == ["ababab", "false"], line("rep"))
    check("an empty list is not 'everyone is connected', and waiting for nobody is an error", line("empty")[:2] == ["false", "false"], line("empty"))
    check("Launch answers true", line("launch") == ["true"], line("launch"))
    check("and works written on the account", line("launch-method") == ["true"], line("launch-method"))
    check("both launches reached the launcher", "TEST launch of beta into 7" in log() and "TEST launch of gamma into 8" in log())
    check("launching an unknown account is an error", line("launch-nobody")[0] == "false" and "nobody" in line("launch-nobody")[1], line("launch-nobody"))
    check("so is leaving out the place", line("launch-noplace")[0] == "false", line("launch-noplace"))
    check("or a place that is no whole number", line("launch-badplace")[0] == "false", line("launch-badplace"))

    loose = line("loose")
    check("waiting for an account outside Account Control says so", loose[0] == "false" and "not in Account Control" in loose[1], loose)
    check("AddToAccountControl adds only the new ones", line("added") == ["1", "true"], line("added"))
    check("nobody is connected yet", line("before") == ["false", "false"], line("before"))
    check("SetAlias sets it, the table shows it and the filter finds it", line("alias") == ["1", "Golden Sword", "Golden Sword", "delta"], line("alias"))
    check("SetAlias works written on the account", line("alias-method") == ["1", "Done"], line("alias-method"))
    check("SetAlias takes a list and \"\" clears it", line("alias-list") == ["2", "true", "true", "true", "0"], line("alias-list"))
    check("an alias over 50 characters is an error", line("alias-long")[0] == "false" and "50" in line("alias-long")[1], line("alias-long"))
    check("so is an unknown account", line("alias-nobody")[0] == "false", line("alias-nobody"))
    check("and leaving out the alias", line("alias-notext")[0] == "false", line("alias-notext"))
    check("a wait that runs out names who is missing", line("short") == ["false", "alpha,beta"], line("short"))
    check("Wait waits", line("waited") == ["true"], line("waited"))

    alpha, beta = await clients("alpha", "beta")
    check("the script notices both connecting", await reached("PHASE ready"), script_output())
    check("WaitForConnection answers true, and the account shows as connected", line("long") == ["true", "nil", "true", "true", "job-alpha"], line("long"))
    check("Connected = true picks them out", line("connected-filter") == ["alpha,beta"], line("connected-filter"))
    check("Message counts only connected clients", line("message") == ["1"], line("message"))
    got = alpha.messages()
    check("and arrives as a message from Account Control", [(m["From"], m["Content"]) for m in got] == [("Account Control", "hello from a script")], got)
    check("Execute went to both", line("execute") == ["2"] and "execute print('hi')" in alpha.inbox and "execute print('hi')" in beta.inbox, (line("execute"), alpha.inbox))

    await asyncio.sleep(0.5)
    check("it is still waiting for alpha to say it is ready", line("ready") is None)
    await alpha.req("Hive.Ready")
    check("then goes on", await reached("PHASE leave"), script_output())
    check("WaitForReady answers true, only alpha is ready", line("ready") == ["true", "true", "false"], line("ready"))

    await alpha.close()
    check("WaitForDisconnect sees alpha leave", await reached("PHASE loop"), script_output())
    check("and answers true", line("gone") == ["true", "false"], line("gone"))
    check("pcall catches a script's own errors", line("error-caught")[0] == "false" and "boom" in line("error-caught")[1], line("error-caught"))

    await asyncio.sleep(1)
    check("the endless loop is still running", not script_done())
    script_stop()
    check("Stop ends a loop inside a sort function that never calls the app and swallows errors", await until(lambda: asyncio.sleep(0, result=script_done()), 8, 0.1) is not None)
    check("and says so", script_output()[-1].endswith("Stopped."), script_output()[-3:])

    await beta.close()


run(main)
