"""A stand-in game window for test_13: four coloured quarters, 1600 x 900 inside. Prints its window handle.
With "blank" it is one plain colour, as a game that has not drawn yet."""
import ctypes, sys, tkinter as tk

COLOURS = ["#202020"] * 4 if "blank" in sys.argv else ["#ff0000", "#00ff00", "#0000ff", "#ffff00"]

ctypes.windll.shcore.SetProcessDpiAwareness(2)
root = tk.Tk()
root.title("Screenshot stand-in")
root.geometry("1600x900+80+80")
canvas = tk.Canvas(root, highlightthickness=0, bd=0)
canvas.pack(fill="both", expand=True)


def paint(event):
    canvas.delete("all")
    w, h = event.width, event.height
    for i, colour in enumerate(COLOURS):
        x, y = i % 2 * w // 2, i // 2 * h // 2
        canvas.create_rectangle(x, y, x + w // 2 + 1, y + h // 2 + 1, fill=colour, outline=colour)


def ready():
    hwnd = ctypes.windll.user32.GetParent(root.winfo_id())
    ctypes.windll.user32.ShowWindow(hwnd, 4)  # SW_SHOWNOACTIVATE
    print(hwnd, flush=True)


canvas.bind("<Configure>", paint)
root.withdraw()
root.after(300, ready)
root.mainloop()
