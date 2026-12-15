#!/usr/bin/env python3
"""LOCAL TEST ONLY. Seeds fake Social Extensions data for your real CVR friends on the dev server.

1. Waits until the mod has connected and uploaded your friend list.
2. For up to 8 friends (named ones from PlayerHistory.tsv first): logs in as them through the dev server's
   API (dev mode skips the CVR check), uploads a test banner, sets a status and marks you as their friend.
3. Gives every other friend a status directly in the test database (cycling ask / all / select / dnd,
   with every 5th friend left without one so you also see the default).
4. Keeps the statuses fresh every 4 minutes (the server ignores statuses older than 15 minutes).
"""
import json, os, sqlite3, sys, time, urllib.error, urllib.request, uuid

BASE = os.environ.get("SX_SEED_BASE", "http://127.0.0.1:5080")
HERE = os.path.dirname(os.path.abspath(__file__))
DB = os.environ.get("SX_SEED_DB", os.path.join(HERE, "..", "data", "sx.db"))
HISTORY = os.path.expanduser("~/.local/share/Steam/steamapps/common/ChilloutVR/UserData/PlayerHistory.tsv")
STATE = os.environ.get("SX_SEED_STATE", os.path.join(HERE, "seeded.json"))
BANNERS = [f"banner{i}.png" for i in [8, 1, 2, 3, 4, 5, 6, 7]]
STATUSES = ["ask", "all", "select", "dnd", None]


def log(*a):
    print(time.strftime("%H:%M:%S"), *a, flush=True)


def db():
    c = sqlite3.connect(DB, timeout=10)
    c.execute("PRAGMA busy_timeout=10000")
    return c


def request(method, path, body=None, token=None, raw=None, ctype="application/json"):
    data = raw if raw is not None else (json.dumps(body).encode() if body is not None else None)
    req = urllib.request.Request(BASE + path, data=data, method=method)
    if data is not None:
        req.add_header("Content-Type", ctype)
    if token:
        req.add_header("Authorization", "Bearer " + token)
    for _ in range(30):
        try:
            with urllib.request.urlopen(req, timeout=30) as r:
                txt = r.read()
                return json.loads(txt) if txt else None
        except urllib.error.HTTPError as e:
            if e.code == 429:  # rate limits (auth: 10/min per IP)
                time.sleep(7)
                continue
            raise RuntimeError(f"{method} {path} -> {e.code} {e.read()[:200]!r}")
    raise RuntimeError(f"{method} {path}: still rate limited")


def login_as(user_id):
    ch = request("POST", "/api/v1/auth/challenge", {"userId": user_id})
    return request("POST", "/api/v1/auth/verify", {"challengeId": ch["challengeId"]})["token"]


def upload(token, path):
    boundary = "sx" + uuid.uuid4().hex
    name = os.path.basename(path)
    ctype = "image/png"
    with open(path, "rb") as f:
        payload = f.read()
    body = (f"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"{name}\"\r\n"
            f"Content-Type: {ctype}\r\n\r\n").encode() + payload + f"\r\n--{boundary}--\r\n".encode()
    return request("POST", "/api/v1/me/banner", raw=body, token=token, ctype="multipart/form-data; boundary=" + boundary)


def names():
    out = {}
    try:
        with open(HISTORY, encoding="utf-8-sig") as f:
            for line in f:
                if line.startswith("#"):
                    continue
                parts = line.rstrip("\n").split("\t")
                if len(parts) >= 2:
                    out[parts[0].lower()] = parts[1]
    except OSError:
        pass
    return out


def find_me():
    """The real account: a verified user who uploaded a friend list (seeded friends have exactly 1 entry: you)."""
    c = db()
    try:
        rows = c.execute("""SELECT u.user_id, COUNT(f.friend_id) n FROM users u JOIN friends f ON f.user_id=u.user_id
                            GROUP BY u.user_id ORDER BY n DESC""").fetchall()
    finally:
        c.close()
    return rows[0][0] if rows and rows[0][1] > 1 else None


def main():
    state = json.load(open(STATE)) if os.path.exists(STATE) else None
    if state is None:
        log("Waiting for the mod to connect and upload your friend list (restart ChilloutVR)...")
        me = None
        while me is None:
            me = find_me()
            if me is None:
                time.sleep(5)
        c = db()
        friends = [r[0] for r in c.execute("SELECT friend_id FROM friends WHERE user_id=?", (me,))]
        c.close()
        known = names()
        friends.sort(key=lambda f: (f not in known, known.get(f, "").lower(), f))
        log(f"Found you ({me}) with {len(friends)} friends.")

        seeded = []
        for i, fid in enumerate(friends):
            seeded.append({"id": fid, "name": known.get(fid, "?"), "status": STATUSES[i % len(STATUSES)], "banner": None})

        for entry, banner in zip(seeded, BANNERS):
            try:
                tok = login_as(entry["id"])
                up = upload(tok, os.path.join(HERE, banner))
                request("PUT", "/api/v1/me/friends", {"friendIds": [me]}, tok)
                if entry["status"]:
                    request("PUT", "/api/v1/me/presence", {"inviteStatus": entry["status"]}, tok)
                request("POST", "/api/v1/auth/logout", token=tok)
                entry["banner"] = banner
                log(f"  banner {banner:12} status {entry['status'] or '-':6} {entry['name']}")
            except Exception as e:
                log(f"  failed for {entry['name']} ({entry['id']}): {e}")

        c = db()
        now = int(time.time())
        with c:
            for e in seeded:
                c.execute("INSERT OR IGNORE INTO friends(user_id, friend_id) VALUES(?, ?)", (e["id"], me))
                if e["status"]:
                    c.execute("INSERT OR REPLACE INTO presence(user_id, invite_status, updated_at) VALUES(?, ?, ?)",
                              (e["id"], e["status"], now))
        c.close()
        state = {"me": me, "friends": seeded}
        json.dump(state, open(STATE, "w"), indent=1)
        log(f"Seeded statuses for {sum(1 for e in seeded if e['status'])} friends. Details in {STATE}")

    ids = [e["id"] for e in state["friends"] if e["status"]]
    log("Keeping statuses fresh every 4 minutes. Stop this to let them expire.")
    while True:
        c = db()
        with c:
            for e in state["friends"]:
                if e["status"]:
                    c.execute("INSERT OR REPLACE INTO presence(user_id, invite_status, updated_at) VALUES(?, ?, ?)",
                              (e["id"], e["status"], int(time.time())))
        c.close()
        time.sleep(240)


if __name__ == "__main__":
    try:
        main()
    except KeyboardInterrupt:
        sys.exit(0)
