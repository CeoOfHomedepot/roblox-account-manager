# seed: team
"""A password an older version saved as it is gets encrypted at the start, and still opens the web server and Account Control."""
import os

from lib import *


async def main():
    text = open(os.path.join(os.environ["RAM_TEST_DIR"], "RAMSettings.ini"), encoding="utf-8-sig").read()
    web = text.split("[WebServer]")[1].split("\n[")[0]
    sealed = [line.split("=", 1)[1].strip() for line in web.splitlines() if line.startswith("PasswordProtected=")]

    check("the settings file no longer holds the password", PASSWORD not in text)
    check("but an encrypted one", len(sealed) == 1 and len(sealed[0]) > 100, sealed)
    check("the web server takes the password", api("GetAccounts")[0] == 200)
    check("and no other", api("GetAccounts", password="wrong pass 1")[0] == 401)
    alpha, = await clients("alpha")
    check("Account Control lets a client in with the same key as before", (await alpha.req("Hive.Accounts")).get("Ok"))


run(main)
