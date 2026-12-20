"""A stand-in Roblox window for test_10: a window titled "Roblox" (in a python process, which is what the test copy's
anti-AFK looks for) that writes down every key and focus change it gets, one line each, to the file it is given."""
import ctypes, sys, time, tkinter as tk

out = sys.argv[1]


def note(text):
    with open(out, "a") as f:
        f.write(f"{time.time():.3f} {text}\n")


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
    note(f"ready {hwnd}")


root.withdraw()
root.after(300, ready)
root.mainloop()
