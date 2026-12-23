"""A stand-in Roblox window for test_10: a window titled "Roblox" (in a python process, which is what the test copy's
anti-AFK looks for) that writes down every key and focus change it gets, one line each, to the file it is given."""
import ctypes, sys, time, tkinter as tk

out = sys.argv[1]


def note(text):
    with open(out, "a") as f:
        f.write(f"{time.time():.3f} {text}\n")


user32 = ctypes.windll.user32
user32.GetForegroundWindow.restype = user32.GetShellWindow.restype = ctypes.c_void_p
user32.SetForegroundWindow.argtypes = user32.IsWindow.argtypes = [ctypes.c_void_p]
before = user32.GetForegroundWindow()  # the window you are using: Tk takes the front when it starts, so it is given back

root = tk.Tk()
root.title("Roblox")
root.geometry("320x200+60+60")
for key in ("Left", "Right", "space"):
    root.bind(f"<KeyPress-{key}>", lambda e, k=key: note(f"down {k}"))
    root.bind(f"<KeyRelease-{key}>", lambda e, k=key: note(f"up {k}"))
root.bind("<FocusIn>", lambda e: note("focus in"))
root.bind("<FocusOut>", lambda e: note("focus out"))


def ready():
    hwnd = ctypes.windll.user32.GetParent(root.winfo_id())  # the top-level window around Tk's frame
    ctypes.windll.user32.ShowWindow(hwnd, 4)  # SW_SHOWNOACTIVATE: opens behind the window you are using, like a Roblox left in the background
    root.update()
    for _ in range(20):
        if user32.GetForegroundWindow() != hwnd:
            break
        user32.SetForegroundWindow(before if before and user32.IsWindow(before) else user32.GetShellWindow())
        time.sleep(0.05)
    note(f"ready {hwnd}")


root.withdraw()
root.after(300, ready)
root.mainloop()
