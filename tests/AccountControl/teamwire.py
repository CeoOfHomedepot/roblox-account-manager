"""One end of a team's connection, for tests that play a PC that does not mean well (see Nexus/TeamWire.cs)."""
import asyncio, base64, hashlib, hmac, json, os, shutil, ssl, struct, subprocess, tempfile

BEAT, HELLO, ASKED, WELCOME, REFUSED, ACCOUNTS, OPENED, SAID, ENDED, TELL, DROP, LAUNCH, CLOSE, RESULT, LEAVE = range(15)
DIGITS = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"


def read_code(code):
    """(address, port, what the certificate's fingerprint begins with, secret)"""
    bits = "".join(f"{DIGITS.index(c):05b}" for c in code if c != "-")
    raw = bytes(int(bits[i:i + 8], 2) for i in range(0, 33 * 8, 8))
    return ".".join(map(str, raw[:4])), raw[4] << 8 | raw[5], raw[6:22], raw[22:32]


def write_code(address, port, fingerprint, secret):
    raw = bytes(map(int, address.split("."))) + struct.pack(">H", port) + fingerprint[:16] + secret
    raw += hashlib.sha256(raw).digest()[:1]
    bits = "".join(f"{b:08b}" for b in raw)
    bits += "0" * (-len(bits) % 5)
    return "".join(DIGITS[int(bits[i:i + 5], 2)] for i in range(0, len(bits), 5))


def b64(data):
    return base64.b64encode(data).decode()


def number_of(fingerprint, key, salt):
    """The number a PC shows (TeamLink.NumberOf)."""
    return str(1000 + int.from_bytes(hmac.digest(key, fingerprint + salt, "sha256")[:8], "little") % 9000)


def certificate():
    """One made with the openssl that comes with Git."""
    tool = shutil.which("openssl") or next(p for p in (r"C:\Program Files\Git\usr\bin\openssl.exe", r"C:\Program Files\Git\mingw64\bin\openssl.exe") if os.path.exists(p))
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    with tempfile.TemporaryDirectory() as folder:
        key, made = os.path.join(folder, "k.pem"), os.path.join(folder, "c.pem")
        subprocess.run([tool, "req", "-x509", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:prime256v1", "-nodes", "-keyout", key, "-out", made, "-days", "9", "-subj", "/CN=Team"], check=True, capture_output=True)
        context.load_cert_chain(made, key)
        return context, hashlib.sha256(ssl.PEM_cert_to_DER_cert(open(made).read())).digest()


class Wire:
    def __init__(self, reader, writer):
        self.reader, self.writer = reader, writer

    @classmethod
    async def to(cls, port, tries=30):
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        context.check_hostname, context.verify_mode = False, ssl.CERT_NONE
        for attempt in range(tries):
            try:
                wire = cls(*await asyncio.open_connection("127.0.0.1", port, ssl=context, limit=2 ** 26))
                break
            except ConnectionResetError:  # only a few strangers of one address are let in at once: when one is gone there is room again
                if attempt == tries - 1:
                    raise
                await asyncio.sleep(0.5)
        wire.fingerprint = hashlib.sha256(wire.writer.get_extra_info("ssl_object").getpeercert(True)).digest()
        return wire

    def send(self, kind, number=0, content=b"", length=None):
        if not isinstance(content, bytes):
            content = (content if isinstance(content, str) else json.dumps(content)).encode()
        self.writer.write(struct.pack("<iBq", len(content) if length is None else length, kind, number) + content)

    async def read(self, timeout=5):
        """(kind, number, content), or None once it ended or nothing came in time. Beats are left out."""
        try:
            while True:
                length, kind, number = struct.unpack("<iBq", await asyncio.wait_for(self.reader.readexactly(13), timeout))
                content = await self.reader.readexactly(length)
                if kind != BEAT:
                    return kind, number, content
        except (asyncio.IncompleteReadError, asyncio.TimeoutError, OSError):
            return None

    async def until(self, kind, timeout=5):
        while (got := await self.read(timeout)) is not None:
            if got[0] == kind:
                return got
        return None

    async def ask(self, key, secret, name="Bad"):
        """Hands in the code as a PC that joins does. Returns the number it would show, or None when it was refused."""
        self.send(HELLO, 0, {"Version": "1", "Name": name, "Key": b64(hashlib.sha256(key).digest()), "Code": b64(secret)})
        got = await self.read()
        if not got or got[0] != ASKED:
            return None
        self.send(HELLO, 0, {"Version": "1", "Key": b64(key)})
        await asyncio.sleep(0.3)
        return number_of(self.fingerprint, key, base64.b64decode(json.loads(got[2])["Salt"]))

    async def take(self, name="Main"):
        """Lets a PC join, as the main PC it handed its code to does."""
        await self.until(HELLO)
        self.send(ASKED, 0, {"Salt": b64(bytes(32))})
        await self.until(HELLO)
        self.send(WELCOME, 0, {"Name": name})

    def close(self):
        self.writer.close()
