"""Checks of tools/release_notes.py. Run by run-tests.ps1."""
import os
import subprocess
import sys
import tempfile
import unittest

TOOL = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "tools", "release_notes.py")
sys.path.insert(0, os.path.dirname(TOOL))
sys.dont_write_bytecode = True

from release_notes import NOTHING, notes  # noqa: E402


class Notes(unittest.TestCase):
    def test_grouped_and_in_order(self):
        self.assertEqual(notes([
            "Phone: new page\n\n- **Old page** - use the new one\n+ **New page** - quicker\n\nCo-Authored-By: X <x@example.com>",
            "Small thing works again",
            "phone: colours\n\n~ **Colours** - easier to read",
        ]), "### Phone\n- **+** **New page** - quicker\n- **~** **Colours** - easier to read\n- **-** **Old page** - use the new one\n\n"
            "### Other\n- Small thing works again\n")

    def test_the_version_is_not_listed(self):
        self.assertEqual(notes(["Version 4.3: a big update with phone control"]), NOTHING)
        self.assertEqual(notes(["Versions page: opens faster"]), "### Versions page\n- Opens faster\n")

    def test_left_out_on_request(self):
        self.assertEqual(notes(["Upkeep of the tests\n\nUpdate log: none"]), NOTHING)

    def test_nothing_twice(self):
        for first, then, left in (
            ("+ **A** - one", "~ **A** - two", "- **+** **A** - one"),
            ("~ **A** - one", "~ **a** - two", "- **~** **a** - two"),
            ("~ **A** - one", "- **A** - two", "- **-** **A** - two"),
            ("- **A** - one", "+ **A** - two", "- **~** **A** - two"),
        ):
            self.assertEqual(notes([f"X: 1\n\n{first}", f"X: 2\n\n{then}"]), f"### X\n{left}\n")

        self.assertEqual(notes(["X: 1\n\n+ **A** - one", "X: 2\n\n- **A** - gone"]), NOTHING)
        self.assertEqual(notes(["Same title", "Same title."]).count("Same"), 1)

        self.assertEqual(notes(["X: 1\n\n+ **A** - one", "Y: 2\n\n+ **A** - one"]), "### X\n- **+** **A** - one\n")

    def test_an_ordinary_list_is_not_removed_things(self):
        self.assertEqual(notes(["PC check: new\n\n- PC check: finds settings\n- Automatic tuning"]), "### PC check\n- New\n")

        self.assertEqual(notes(["PC check: new\n\n- **Launching**: waited for the fix"]), "### PC check\n- New\n")

    def test_nothing_goes_missing(self):
        self.assertEqual(notes(["Hive: bug fixes", "Phone: bug fixes"]), "### Hive\n- Bug fixes\n\n### Phone\n- Bug fixes\n")
        self.assertEqual(notes(["X: 1\n\n+ **Dark mode**", "Y: 1\n\n+ **Dark mode**"]), "### X\n- **+** **Dark mode**\n\n### Y\n- **+** **Dark mode**\n")
        self.assertEqual(notes(["Version 4.4: new look\n\n+ **Colours** - labels"]), "- **+** **Colours** - labels\n")
        self.assertEqual(notes(["Release 5 accounts at once"]), "- Release 5 accounts at once\n")
        self.assertEqual(notes(["Version 2 of the web API"]), "- Version 2 of the web API\n")
        self.assertEqual(notes(["X: 1\n\n+ **A** - finds what\n  is slow\nCo-Authored-By: B <b@example.com>\n+ **B:** foo\n~ quicker\n+ **C++** support"]),
                         "### X\n- **+** **A** - finds what is slow\n- **+** **B** - foo\n- **+** **C++** - support\n- **~** quicker\n")
        self.assertEqual(notes(["X: 1\n\n+ **+** - plus\n+ **-** - minus"]).count("\n"), 3)
        self.assertEqual(notes(["X: 1\n\n~ **A** - one", "X: 2\n\n~ **A**"]), "### X\n- **~** **A** - one\n")

    def test_reverted(self):
        self.assertEqual(notes(["X: leader", 'Revert "X: leader"\n\nThis reverts commit 1.']), NOTHING)
        for again in ('Reapply "X: leader"', 'Revert "Revert "X: leader""'):
            self.assertEqual(notes(["X: leader", 'Revert "X: leader"', again]), "### X\n- Leader\n")
        self.assertEqual(notes(['Revert "Older thing"']), '- Revert "Older thing"\n')

    def test_a_sentence_is_no_feature(self):
        self.assertEqual(notes(["Importing accounts no longer drops an alias: it is shortened"]),
                         "- Importing accounts no longer drops an alias: it is shortened\n")

    def test_from_git(self):
        with tempfile.TemporaryDirectory() as folder:
            def git(*words):
                subprocess.run(["git", "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", *words],
                               cwd=folder, check=True, stdout=subprocess.DEVNULL)

            def tool(*words):
                return subprocess.run([sys.executable, TOOL, *words], cwd=folder, check=True, stdout=subprocess.PIPE).stdout.decode("utf-8")

            git("init", "-q")
            git("commit", "-q", "--allow-empty", "-m", "First")
            git("tag", "v1")
            git("commit", "-q", "--allow-empty", "-m", "Café: two", "-m", "+ **Ünï “x”** - ok…")
            git("commit", "-q", "--allow-empty", "-m", "Third")
            self.assertEqual(tool("v1"), "### Café\n- **+** **Ünï “x”** - ok…\n\n### Other\n- Third\n")
            self.assertEqual(tool(""), "- Third\n")

            # Two lines of work: what is out through the second one is not news either
            git("checkout", "-q", "-b", "out", "v1")
            git("commit", "-q", "--allow-empty", "-m", "Out: already")
            git("checkout", "-q", "-b", "next")
            git("commit", "-q", "--allow-empty", "-m", "New: thing")
            self.assertEqual(tool("v1", "out"), "### New\n- Thing\n")
            self.assertEqual(tool("v1"), "### Out\n- Already\n\n### New\n- Thing\n")


if __name__ == "__main__":
    unittest.main()
