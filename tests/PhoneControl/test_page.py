"""Checks of the Account Control part of the phone page (Resources\\Phone.html) in a headless Chrome, with made-up answers.

  python test_page.py            nothing is contacted; the page and the browser's profile are in a throw-away folder
"""
import html, json, pathlib, re, subprocess, sys, tempfile

HERE = pathlib.Path(__file__).resolve().parent
PAGE = (HERE / "../../RBX Alt Manager/Resources/Phone.html").resolve().read_text(encoding="utf-8")
CHROME = r"C:\Program Files\Google\Chrome\Application\chrome.exe"

SETUP = """<script>
var RUNS = [], SCRIPTS = [], SETS = [], LOOKS = 0, HANG = false, RESULT = [], RELEASE = [];
var ID = function (n) { return "AAAAAAAAAA" + "AEIMQUYcgk"[n]; };
var N = { m: "0000000000000001", on: true, x: true, o: ["one"], s: [["s1", "Farm all", false], ["s2", "Trade", true]],
  c: [["c1", "Farm", [["n1", "Sell automatically", "b"], ["n2", "Sell at", "n", [0, 10, 1]], ["n3", "Area", "o", [["o1", "Cave"], ["o2", "Forest"]]], ["n4", "What it says when somebody comes near", "t"]],
    [["g1", "Every account", [[true, false], [5, true], ["o1", false], ["hi", false]]], ["g2", "Group Farmers", [[false, true], [5, false], ["o1", false], ["hi", false]]]]]],
  i: [[ID(1), "Alpha", true, "Ready  \\u00b7  Gold 12,450  \\u00b7  Level 31  \\u00b7  Zone Volcano island  \\u00b7  Quest 14 of 20"], [ID(2), "Bravo", true, ""], [ID(3), "Charlie", false, ""]] };
var S = { a: "1", c: "1", l: "1", f: { i: [], n: [] }, k: { p: [], g: [] }, v: { o: [], h: false, p: null } }, first = true;
var never = function (signal) { return new Promise(function (_, no) { if (signal) signal.addEventListener("abort", function () { no(new Error("aborted")); }); }); };
var reply = function (body) { return Promise.resolve({ status: 200, ok: true, json: function () { return Promise.resolve(JSON.parse(JSON.stringify(body))); } }); };
var later = function (list, how) { list.push(JSON.parse(how.body)); return new Promise(function (yes) { RELEASE.push(function () { yes({ status: 200, ok: true, json: function () { return Promise.resolve({ m: "Done" }); } }); }); }); };
window.fetch = function (url, how) {
  if (url.indexOf("/api/n") === 0) { LOOKS++; if (HANG) return never(how.signal); N.m = ("000000000000000" + LOOKS).slice(-16); return reply(N); }
  if (url === "/api/run") return later(RUNS, how);
  if (url === "/api/script") return later(SCRIPTS, how);
  if (url === "/api/setting") return later(SETS, how);
  if (first) { first = false; return reply(S); }
  if (!sessionStorage.getItem("again")) return wait(300).then(function () { sessionStorage.setItem("again", "1"); return reply({ r: "0000000000000001" }); }); // the app was updated
  return never(how.signal);
};
var $id = function (id) { return document.getElementById(id); };
var wait = function (ms) { return new Promise(function (done) { setTimeout(done, ms); }); };
var check = function (what, ok) { RESULT.push([what, !!ok]); };
window.onerror = function (m) { RESULT.push(["no error: " + m, false]); };
var type = function (text) { $id("code").value = text; $id("code").dispatchEvent(new Event("input")); };
(async function () {
  if (!sessionStorage.getItem("again")) { await wait(100); type("half a script"); return never(); }
  await wait(200);
  check("a script being written is still there when the page loaded itself again", $id("code").value === "half a script" && !sessionStorage.getItem("typed"));
  HANG = true;
  $id("tabControl").click();
  await wait(100);
  check("before the first answer it says it is loading", /Loading/.test($id("controlSub").textContent) && $id("controlSwitch").offsetParent === null);
  HANG = false;
  await wait(15000);
  check("a question that is never answered is asked again", LOOKS > 1 && $id("clients").children.length === 3);

  var boxes = function () { return $id("clients").querySelectorAll("input"); };
  if (!boxes().length) { $id("tabGames").click(); $id("tabControl").click(); await wait(500); }
  boxes()[0].click();
  type("print(1)");
  await wait(5000);
  check("what was typed and chosen survives refreshes", boxes()[0].checked && !boxes()[1].checked && $id("code").value === "print(1)" && !$id("runCode").disabled);

  var note = $id("clients").querySelector(".sub");
  check("everything a script shows can be read", note.scrollWidth <= note.clientWidth);
  check("nothing is wider than the phone", Array.prototype.every.call(document.querySelectorAll("#main *"), function (e) { return e.getBoundingClientRect().right <= 360; }));

  $id("runCode").click();
  await wait(5000); // the list was drawn again meanwhile
  $id("runCode").click();
  check("a second tap while the first is on its way does not run it twice", RUNS.length === 1);
  RELEASE.forEach(function (go) { go(); }); RELEASE = [];
  await wait(100);
  check("afterwards it can be run again", !$id("runCode").disabled);

  $id("scripts").querySelector("button").click();
  await wait(5000);
  $id("scripts").querySelector("button").click();
  check("nor start a saved script twice", SCRIPTS.length === 1);
  RELEASE.forEach(function (go) { go(); }); RELEASE = [];
  await wait(100);
  check("afterwards it can be started again", !$id("scripts").querySelector("button").disabled);

  var edit = function (n) { return $id("settings").children[n].querySelector("input,select"); };
  check("script settings are shown with their values", $id("settings").children.length === 4 && edit(0).checked && edit(1).value === "5" && edit(2).value === "o1" && edit(2).selectedOptions[0].textContent === "Cave" && $id("settings").querySelectorAll("button").length === 1);
  check("they fit the phone too", Array.prototype.every.call(document.querySelectorAll("#settingsBox *"), function (e) { return e.getBoundingClientRect().right <= 360; }));
  edit(1).focus(); edit(1).value = "8";
  N.c[0][3][0][2][0][0] = false;
  await wait(5000);
  check("a number being typed is not overwritten", edit(1).value === "8");
  edit(1).dispatchEvent(new Event("change")); edit(1).blur();
  await wait(100);
  check("a changed one is sent once", SETS.length === 1 && SETS[0].s === "c1" && SETS[0].g === "g1" && SETS[0].n === "n2" && SETS[0].v === 8 && edit(1).disabled);
  RELEASE.forEach(function (go) { go(); }); RELEASE = [];
  await wait(3000);
  check("afterwards the page shows what the PC has", edit(1).value === "5" && !edit(1).disabled && !edit(0).checked);
  edit(1).value = "abc"; edit(1).dispatchEvent(new Event("change"));
  check("what is no number is not sent", SETS.length === 1 && edit(1).value === "5");
  edit(1).value = "1e999"; edit(1).dispatchEvent(new Event("change"));
  check("nor one too large to be one, which would reset it", SETS.length === 1 && edit(1).value === "5");
  var sent = [];
  for (var typed of ["50,000", "1,5", "-1,234,567.5", "0,125"]) {
    edit(1).focus(); edit(1).value = typed; edit(1).dispatchEvent(new Event("change"));
    sent.push(SETS[SETS.length - 1].v);
    RELEASE.forEach(function (go) { go(); }); RELEASE = [];
    await wait(700);
  }
  check("commas are taken as they are meant", sent.join() === "50000,1.5,-1234567.5,0.125");
  $id("settingsFor").value = "g2"; $id("settingsFor").dispatchEvent(new Event("change"));
  await wait(5000);
  check("a group can be chosen, and stays chosen", $id("settingsFor").value === "g2" && $id("settings").querySelectorAll("button").length === 1 && $id("settings").children[0].querySelector("button"));

  RUNS = [];
  check("a pasted script is not cut off unseen", !$id("code").hasAttribute("maxlength"));
  type(new Array(20002).join("a"));
  $id("runCode").click();
  check("one that is too long is not sent, and that is said", RUNS.length === 0 && /20,?000/.test($id("said").textContent) && !$id("said").hidden);

  N.on = false; N.i = []; N.w = "Port 5242 is in use.";
  await wait(3000);
  check("off, it does not say there are no accounts", !/No accounts yet/.test($id("clients").textContent));
  check("why it is off is shown", /Port 5242/.test($id("control").innerText));
  delete N.w; N.on = true;
  await wait(3000);
  check("and goes when it is over", !/Port 5242/.test($id("control").innerText));
})().catch(function (x) { RESULT.push(["the checks ran: " + x, false]); }).then(function () {
  var out = document.createElement("pre"); out.id = "RESULT"; out.textContent = JSON.stringify(RESULT); document.body.appendChild(out);
});
</script>
<script>
"use strict";"""

page = PAGE.replace("\r\n", "\n").replace('<script>\n"use strict";', SETUP, 1)
# A window can't be made as narrow as a phone, so the page is
page = page.replace("</style>", "html{width:360px}</style>", 1)

with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as folder:
    file = pathlib.Path(folder) / "page.html"
    file.write_text(page, encoding="utf-8")
    shown = subprocess.run([CHROME, "--headless=new", "--disable-gpu", f"--user-data-dir={folder}/profile", "--window-size=500,1000", "--virtual-time-budget=90000", "--dump-dom", file.as_uri()],
                           capture_output=True, timeout=90).stdout.decode("utf-8", "replace")

found = re.search(r'<pre id="RESULT">(.*?)</pre>', shown, re.S)
if not found: sys.exit("FAILED: the page did not finish")
results = json.loads(html.unescape(found[1]))
for what, ok in results:
    if not ok: print("FAILED: " + what)
bad = sum(not ok for _, ok in results)
print(f"{len(results) - bad} passed, {bad} failed")
sys.exit(1 if bad else 0)
