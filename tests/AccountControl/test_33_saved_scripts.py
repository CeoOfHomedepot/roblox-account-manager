# seed: team Scripts=1
# page: Executor
"""The Executor tab's saved scripts, worked as the user would: no order of clicks, and nothing that happens to the files
outside the app, may lose what was typed or saved. And an account never gets half a script while it is being saved."""
import asyncio, ctypes, time

from lib import *

FOLDER = os.path.join(DIR, "Roblox Scripts")


def path(name):
    return os.path.join(FOLDER, name + ".lua")


def read(name):
    return open(path(name), encoding="utf-8", newline="").read() if os.path.exists(path(name)) else None


def write(name, code):
    with open(path(name), "w", encoding="utf-8", newline="") as file:
        file.write(code)


def peek(more):
    """Has the file open much of the time, sharing it for everything, as an antivirus does."""
    open_file, close = ctypes.windll.kernel32.CreateFileW, ctypes.windll.kernel32.CloseHandle
    open_file.restype, open_file.argtypes = ctypes.c_void_p, [ctypes.c_wchar_p] + [ctypes.c_uint32] * 2 + [ctypes.c_void_p] + [ctypes.c_uint32] * 2 + [ctypes.c_void_p]
    close.argtypes = [ctypes.c_void_p]
    while more():
        handle = open_file(path("Back"), 0x80000000, 7, None, 3, 0, None)
        time.sleep(0.03)
        close(handle)
        time.sleep(0.03)


async def page(do, what="", wait=True):
    here = os.path.join(os.path.dirname(os.path.abspath(__file__)), "library_page.ps1")
    process = await asyncio.create_subprocess_exec("powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", here, "-Do", do, "-With", what, stdout=-1, stderr=-1)
    if not wait:  # what opens a message only ends once that is answered
        return process
    out, problem = await process.communicate()
    if problem.strip():
        print("       ", do, what, problem.decode(errors="replace")[:300])
    return out.decode("utf-8", errors="replace").rstrip("\r\n")


async def main():
    alpha, beta, gamma = await clients("alpha", "beta", "gamma")
    adds = read("Adds")

    # large, with letters and line ends that must come through as they are
    big = "-- \u00e9\r\n" + "print('x \"y\"')\r\n" * 13000
    write("Big", big)
    got = await asyncio.gather(*[each.req("Script.Get", Name="Big", timeout=30) for each in (alpha, beta, gamma) for _ in range(15)])
    check("45 loads of 200 KB at once", all(each.get("Code") == big for each in got), [each.get("Error") for each in got])

    await page("pick", "Adds")
    check("a script that is picked is in the box", (await page("box")).split() == adds.split(), await page("box"))
    check("and the page says how accounts run it", await page("says") == 'Any account can run it with Nexus:Load("Adds").', await page("says"))

    # changed outside
    write("Adds", "return 'changed outside'")
    await page("list")
    check("one that was changed outside shows as it is now", await page("box") == "return 'changed outside'", await page("box"))

    await page("type", "return 'mine'")
    check("the page says that it is not saved", "not saved" in await page("says"), await page("says"))
    write("Adds", "return 'changed again'")
    await page("press", "Save")
    asked = await page("asked")
    check("saving over a change from outside is asked first", "Adds" in asked, asked)
    if asked:
        await page("answer", "No")
    check("and with No both are kept", read("Adds") == "return 'changed again'" and await page("box") == "return 'mine'", (read("Adds"), await page("box")))
    await page("press", "Save")
    if await page("asked"):
        await page("answer", "Yes")
        await asyncio.sleep(0.5)
    check("with Yes it is saved", read("Adds") == "return 'mine'", read("Adds"))
    await page("press", "Save")
    check("and not asked again", await page("asked") == "" and (await gamma.req("Script.Get", Name="Adds")).get("Code") == "return 'mine'")

    # emptied: what is typed next is another script
    for button in "Clear", "New":
        await page("press", button)
        check(f"after {button} no saved script is open", (await page("box"), await page("picked")) == ("", "") and "Nexus:Load" not in await page("says"), (await page("picked"), await page("says")))
        await page("type", "return 'something new'")
        await page("press", "Save")
        asked = await page("asked")
        check("and saving what is typed then asks for a name", "Name this script" in asked, asked)
        if asked:
            await page("answer", "Cancel")
        check("and leaves the script that was open alone", read("Adds") == "return 'mine'", read("Adds"))
        await page("press", "Clear")
        await page("pick", "Adds")
        check("it can be opened again", await page("box") == "return 'mine'", await page("box"))

    # another one is picked, but the changes are kept
    await page("type", "return 'more'")
    picking = await page("pick", "Breaks", False)
    asked = await page("shut")
    check("picking another one with unsaved changes asks", asked == "shut", (await picking.communicate())[1].decode(errors="replace"))
    check("and without a yes everything stays", (await page("box"), await page("picked")) == ("return 'more'", "Adds"), (await page("box"), await page("picked")))
    await page("type", "return 'mine'")

    # removed outside: the box now has the only copy
    os.remove(path("Adds"))
    await page("list")
    await page("press", "New")
    asked = await page("asked")
    check("text whose file was removed is not thrown away without asking", "not saved" in asked, asked)
    if asked:
        await page("answer", "No")
    check("and stays", await page("box") == "return 'mine'", await page("box"))
    await page("press", "Save")
    await page("name", "Back")
    await page("answer", "OK")
    await asyncio.sleep(0.5)
    check("and can be saved again", read("Back") == "return 'mine'", read("Back"))

    # saved while accounts load it: always a whole one
    # and another program may be reading the file for a moment, as an antivirus does
    size = 900_000
    await page("fill", str(size))
    going, got, wrong = True, 0, []

    async def load(client):
        nonlocal got
        while going:
            r = await client.req("Script.Get", Name="Back")
            code = r.get("Code")
            if not r["Ok"] or code != "return 'mine'" and len(code) != size + 2:
                wrong.append(str(r)[:120])
            got += 1

    loading = [asyncio.create_task(load(each)) for each in (alpha, beta, gamma)]
    peeking = asyncio.create_task(asyncio.to_thread(peek, lambda: going))
    for _ in range(8):
        await page("press", "Save")
    going = False
    await asyncio.gather(peeking, *loading)
    check(f"{got} loads during 8 saves all got a whole script", not wrong and got > 20, wrong[:3])
    problem = await page("asked")
    check("and every save worked", not problem, problem)
    if problem:
        await page("answer", "OK")
    check("nothing is left next to the scripts", all(each.endswith(".lua") for each in os.listdir(FOLDER)), os.listdir(FOLDER))

    # closing the app
    await page("type", "return 'not saved yet'")
    await page("close")
    asked = await page("asked")
    check("closing the app with unsaved changes asks first", "Back" in asked and "app closes" in asked, asked)
    if asked:
        await page("answer", "Keep it open")
        await asyncio.sleep(1)
        check("and keeps them", await page("box") == "return 'not saved yet'")


if __name__ == "__main__":
    run(main)
