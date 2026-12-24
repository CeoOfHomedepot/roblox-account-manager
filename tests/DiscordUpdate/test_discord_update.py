"""python tests/DiscordUpdate/test_discord_update.py (posts only to a stand-in on this PC)"""
import http.server
import json
import pathlib
import sys
import threading
import unittest

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[2] / "tools"))
import discord_update as du

ROLE = "123456789012345678"


class Fake(http.server.BaseHTTPRequestHandler):
    answers, seen = [], []

    def do_POST(self):
        self.seen.append((self.path, json.loads(self.rfile.read(int(self.headers["Content-Length"])))))
        self.send_response(self.answers.pop(0))
        self.send_header("Retry-After", "0.3")
        self.send_header("Content-Length", "0")
        self.end_headers()

    def log_message(self, *args):
        pass


class Tests(unittest.TestCase):
    def send(self, *answers):
        Fake.answers, Fake.seen = list(answers), []
        server = http.server.HTTPServer(("127.0.0.1", 0), Fake)
        threading.Thread(target=server.serve_forever, daemon=True).start()

        try:
            du.post(f"http://127.0.0.1:{server.server_port}/hook", du.message("4.3.16", "- One", ROLE), wait=lambda s: None)
        finally:
            server.shutdown()
            server.server_close()

        return Fake.seen

    def test_only_the_role_is_pinged(self):
        body = du.message("4.3.16", "- @everyone <@&999999999999999999>", ROLE)
        self.assertEqual(body["allowed_mentions"], {"parse": [], "roles": [ROLE]})
        self.assertTrue(body["content"].startswith(f"<@&{ROLE}>"))

    def test_links_and_formatting(self):
        text = du.description("- Fixed a_b_c (https://github.com/x/y)\r\n\r\n* See http://a.b now\n")
        self.assertEqual(text, "- Fixed a\\_b\\_c\n- See now")

    def test_added_changed_removed(self):
        notes = ("### PC Check\n- **+** **One_click** - finds *slow* settings\n- **~** quicker\n\n"
                 "### Other\n- **-** **Old box**\n- A **bold** title\n")
        self.assertEqual(du.description(notes),
                         "### PC Check\n\U0001F7E2 Added: **One\\_click** - finds \\*slow\\* settings\n\U0001F7E1 Changed: quicker\n"
                         "### Other\n\U0001F534 Removed: **Old box**\n- A bold title")

    def test_own_emojis(self):
        own = du.emojis("added:123456789012345678 changed:x removed:223456789012345678")
        self.assertEqual(du.message("4.3.17", "- **+** **A**\n- **~** **B**\n- **-** **C**", ROLE, own)["embeds"][0]["description"],
                         "<:added:123456789012345678> Added: **A**\n\U0001F7E1 Changed: **B**\n<:removed:223456789012345678> Removed: **C**")
        self.assertEqual(du.emojis(""), {})

    def test_cut_off_without_a_bare_header(self):
        text = du.description("### One\n- **+** **A** - " + "x" * 3900 + "\n### Two\n- **+** **B** - " + "y" * 200 + "\n### Three\n- c")
        self.assertLessEqual(len(text), 4096)
        self.assertTrue(text.endswith("x\n- ...and 2 more"))

    def test_empty_and_long(self):
        self.assertTrue(du.description("\n"))
        long = du.description("\n".join(f"- change number {i} " + "x" * 80 for i in range(200)))
        self.assertLessEqual(len(long), 4096)
        self.assertRegex(long, r"- \.\.\.and \d+ more$")
        self.assertLessEqual(len(du.description("- " + "_" * 9000)), 4096)

    def test_bad_input(self):
        for version, role in (("test-x", ROLE), ("4.3.16", "everyone")):
            with self.assertRaises(ValueError):
                du.message(version, "", role)

        self.assertIsNone(du.WEBHOOK.fullmatch("https://evil.example/api/webhooks/1/a"))
        self.assertTrue(du.WEBHOOK.fullmatch("https://discord.com/api/webhooks/123/ab-C_d"))

    def test_post(self):
        self.assertEqual(self.send(200)[0][0], "/hook?wait=true")
        self.assertEqual(len(self.send(429, 200)), 2)

        with self.assertRaises(RuntimeError):
            self.send(500)

        self.assertEqual(len(Fake.seen), 1)  # it may have been posted: never twice


if __name__ == "__main__":
    unittest.main()
