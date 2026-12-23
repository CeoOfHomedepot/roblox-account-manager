# seed: crowd
"""Shared memory under load: watchers that read are never dropped and end with the newest value, watchers that do not read
cost little memory and leave none behind, and a full store is not written to the disk every second."""
import asyncio, ctypes, json, os, subprocess, time

from lib import *

S = "Hive.Shared."
FILE = os.path.join(DIR, "AccountControlShared.json")


def app_memory():
    """The app's own memory in MB."""
    class Counters(ctypes.Structure):
        _fields_ = [("Size", ctypes.c_uint32), ("Faults", ctypes.c_uint32)] + [(f"c{i}", ctypes.c_size_t) for i in range(8)] + [("Private", ctypes.c_size_t)]

    listening = subprocess.run(["netstat", "-ano", "-p", "tcp"], capture_output=True, text=True).stdout.splitlines()
    pid = next(int(line.split()[-1]) for line in listening if f":{PORT} " in line and "LISTENING" in line)
    kernel = ctypes.WinDLL("kernel32")
    kernel.OpenProcess.restype = ctypes.c_void_p
    handle = ctypes.c_void_p(kernel.OpenProcess(0x1010, False, pid))

    def read():
        now = Counters(Size=ctypes.sizeof(Counters))
        assert ctypes.WinDLL("psapi").GetProcessMemoryInfo(handle, ctypes.byref(now), now.Size)
        return now.Private / 1e6

    return read


async def main():
    memory = app_memory()
    all_of_them = await clients(*[f"w{i}" for i in range(1, 11)], "f1", "f2", "f3", "solo")
    writer, watchers = all_of_them[0], all_of_them[1:]

    # Every value there may be, changing over and over
    for each in watchers:
        for i in range(98):
            await each.send(S + "Watch", Key="p" * 60 + f"{i}*")  # to compare every change with
        await each.req(S + "Watch", Key="*")
    n, end = 0, time.time() + 8
    while time.time() < end:
        for i in range(2000):
            n += 1
            await writer.send(S + "Set", Key=f"k{i}", Value=str(n))
        await writer.req(S + "Get", Key="k0", timeout=30)
    await asyncio.sleep(2)

    check("no watcher that reads is dropped", all(each.ws.state.name == "OPEN" for each in watchers), [each.ws.state.name for each in watchers])
    older = missed = 0
    for each in watchers:
        last = {}
        for message in each.take():
            if message.startswith("hive:shared "):
                change = json.loads(message[12:])
                older += int(change["Version"]) < last.get(change["Key"], (0, 0))[0]
                last[change["Key"]] = (int(change["Version"]), change["Value"])
        missed += sum(last.get(f"k{i}", (0, 0))[1] != n - 1999 + i for i in range(2000))
    check("each ends with the newest value of every key, and never hears an older one after a newer one", older == missed == 0, (older, missed))

    for i in range(1, 2000):
        await writer.send(S + "Set", Key=f"k{i}")
    for i in range(30):
        await writer.req(S + "Set", Key=f"large{i}", Value=json.dumps("y" * 60000), timeout=30)
    await writer.req(S + "Set", Key="k0", Value="1")
    await asyncio.sleep(1.5)

    # A full store is a few MB: one small change after another does not write all of it each second
    times, end = set(), time.time() + 9
    while time.time() < end:
        await writer.req(S + "Add", Key="k0", Amount="1")
        times.add(os.stat(FILE).st_mtime_ns)
        await asyncio.sleep(0.05)
    check("a full store is saved every few seconds, not every second", len(times) <= 4, len(times))

    # Large values, to accounts that take nothing in any more
    r = await writer.req(S + "Set", Key="large0", Value=json.dumps("y" * 60000))
    check("a large value is not sent back to whoever set it", r["Ok"] and "Value" not in r, len(json.dumps(r)))
    await asyncio.sleep(1)
    before = most = memory()
    for each in watchers:
        each.ws.transport.pause_reading()
    end, n = time.time() + 5, 0
    while time.time() < end:
        for i in range(30):
            n += 1
            await writer.send(S + "Set", Key=f"large{i}", Value=json.dumps(f"{n}" + "y" * 55000))
        await writer.req(S + "Get", Key="k0", timeout=30)
        most = max(most, memory())
    check("13 accounts that stopped reading cost little memory", most - before < 250, (before, most))
    await asyncio.sleep(12)
    for _ in range(150):  # some work, so what is not used any more is given back
        await writer.req(S + "All", timeout=30)
        writer.take()
    check("and none once they were dropped", memory() - before < 120, (before, memory()))


run(main)
