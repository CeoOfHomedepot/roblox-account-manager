# seed: team WebServer.Password=five5
# signed-in
"""A saved password under 6 characters opens nothing, not even for who sends it."""
from webreplies import *


async def main():
    compare("short password", [("/GetAccounts", {"password": False, "headers": {"X-RAM-Password": "five5"}}), ("/GetAccounts?Password=five5", {"password": False}), ("/GetAccounts", {"password": False}), ("/Running", {"password": False})])


run(main)
