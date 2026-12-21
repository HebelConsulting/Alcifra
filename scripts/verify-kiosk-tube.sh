#!/usr/bin/env bash
# Verify that the kiosk's Tube demo holds what tools/kiosk/tube-seed.sh files, and that every video plays.
#
# WHY: on 2026-11-12 the nightly seed stopped before filing a single video (an `acl revoke` the API refused), and the
# Tube host served an empty catalogue for hours. Every other rollout check passed: logins, mail and populate know nothing
# of the Tube host, and an empty catalogue is a valid answer. So this check asks the public video host, anonymously, as a
# PeerTube client does, and compares against what the seed promises rather than against a number typed here.
#
# WHAT: from the seed it reads each `video "$<parent>" <slug> "<title>" …` call and each `alcifra document reference`.
# A video filed in Workshop is listed only through its references, so the expected catalogue size is the videos filed
# in a channel plus the references. Then, against the host:
#   - the catalogue lists exactly that many entries, and every seeded title;
#   - each video's file and thumbnail address answer 302 to storage, and storage serves the first byte of each;
#   - each video's embed page answers 200, the page other sites frame (Tube ADR 0005).
#
#   scripts/verify-kiosk-tube.sh [video host] [seed script]
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."
host="${1:-tube.demo.alcifra.dev}"
seed="${2:-tools/kiosk/tube-seed.sh}"

python3 -I - "$host" "$seed" <<'PY'
import json, re, sys, urllib.error, urllib.parse, urllib.request
host, seed = sys.argv[1], sys.argv[2]
text = open(seed, encoding="utf-8").read()

# THE MODULE'S OWN RULE (VideoCatalogue.PlacementsAsync): the catalogue holds one entry PER CHANNEL a published video
# is in — sitting in the channel, or referenced into it. A playlist only ORDERS what a channel already offers, so a
# reference into a playlist adds no entry, and a video whose only home is a playlist is shown NOWHERE (that was #2630:
# three clips filed into "About the demo" and never offered). The expectation is placements, never call counts.
videos = []   # (the variable the filing was captured into, its parent variable, its title)
# A bare call may carry env assignments (VIDEO_SECONDS=21 VIDEO_LANGUAGE=de video "$decorators" …): the three
# decorators.ro clips do, and a regex that only knew `^video` silently left them out of the expected count.
for m in re.finditer(
        r'^(\w+)="\$\((?:[^)]*?)video "\$(\w+)" [\w-]+ "([^"]+)"'
        r'|^(?:\w+=(?:"[^"]*"|\S+)\s+)*video "\$(\w+)" [\w-]+ "([^"]+)"', text, re.M):
    videos.append((m.group(1), m.group(2), m.group(3)) if m.group(1) else (None, m.group(4), m.group(5)))
if not videos:
    sys.exit(f"FAIL  read no video from {seed}: the seed's shape changed, so this check must change with it")
channels = set(re.findall(r'^(\w+)="\$\(alcifra document folder [^\n]*--mask "Tube Channel"', text, re.M))
if not channels:
    sys.exit("FAIL  read no channel from the seed: the seed's shape changed, so this check must change with it")
noindex = set(re.findall(r'"([^"]+)" \| alcifra module settings set tube tube\.noindex\.channels', text))
index_of = {var: i for i, (var, _, _) in enumerate(videos) if var}
referenced = {}   # channel variable -> the indexes referenced into it
for m in re.finditer(r'^alcifra document reference "\$(\w+)" --into "\$(\w+)"', text, re.M):
    if m.group(1) in index_of:
        referenced.setdefault(m.group(2), set()).add(index_of[m.group(1)])
expected = sum(
    len({i for i, (_, parent, _) in enumerate(videos) if parent == channel} | referenced.get(channel, set()))
    for channel in channels)
titles = {title for _, _, title in videos}

failed = []
def ok(line): print(f"  ok    {line}")
def fail(line): print(f"  FAIL  {line}"); failed.append(line)

if not noindex:
    fail("read no noindex channel from the seed: the exclusion would go unchecked")

class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs): return None
plain = urllib.request.build_opener(NoRedirect)

def get(url, first_byte=False, follow=True):
    req = urllib.request.Request(url, headers={"Range": "bytes=0-0"} if first_byte else {})
    try:
        return (urllib.request.urlopen if follow else plain.open)(req, timeout=30)
    except urllib.error.HTTPError as e:
        return e

with get(f"https://{host}/api/v1/videos?count=100") as r:
    catalogue = json.load(r)
listed = catalogue.get("data", [])
names = {v["name"] for v in listed}
(ok if catalogue.get("total") == expected else fail)(f"catalogue lists {catalogue.get('total')} entries, the seed promises {expected}")
for title in sorted(titles):
    (ok if title in names else fail)(f"listed: {title}")

seen = set()
for video in listed:
    uuid = video["uuid"]
    if uuid in seen:
        continue
    seen.add(uuid)
    name = video["name"]
    channel_name = (video.get("channel") or {}).get("displayName", "")
    with get(f"https://{host}/api/v1/videos/{uuid}") as r:
        detail = json.load(r)
    files = [f["fileUrl"] for f in detail.get("files", []) if f.get("fileUrl")]
    if not files:
        fail(f"{name}: the video names no file")
        continue
    for label, url in (("file", files[0]), ("thumbnail", f"https://{host}/files/{uuid}/thumbnail")):
        r = get(url, follow=False)
        location = r.headers.get("Location", "")
        if r.status != 302 or not location.startswith("https://"):
            fail(f"{name}: {label} address answered {r.status}, not a redirect to storage")
            continue
        with get(location, first_byte=True) as s:
            (ok if s.status in (200, 206) else fail)(f"{name}: {label} served from storage ({s.status})")
    with get(f"https://{host}/videos/embed/{uuid}") as r:
        (ok if r.status == 200 else fail)(f"{name}: embed page ({r.status})")
    if channel_name in noindex:
        with get(f"https://{host}/videos/watch/{uuid}") as r:
            (ok if r.headers.get("X-Robots-Tag") == "noindex" else fail)(f"{name}: video page is noindex")

# The pages address channels and playlists BY NAME (Tube ADR 0013): a guid-shaped address coming back is the churn
# regression (a shared link dying at the next reset), so the seeded names are pinned here.
channels = re.findall(r'alcifra document folder "([^"]+)" --parent "\$channels" --mask "Tube Channel"', text)
product = re.search(r'alcifra_channel="\$\(alcifra document folder "([^"]+)"', text)
playlists = re.findall(r'alcifra document folder "([^"]+)" --parent "\$alcifra_channel" --mask "Tube Playlist"', text)
if not channels or not product:
    fail(f"read no channel from {seed}: the seed's shape changed, so this check must change with it")
for channel in channels:
    url = f"https://{host}/c/{urllib.parse.quote(channel, safe='')}"
    with get(url) as r:
        (ok if r.status == 200 else fail)(f"channel page by name: {channel} ({r.status})")
        if channel in noindex:
            (ok if r.headers.get("X-Robots-Tag") == "noindex" else fail)(f"channel page is noindex: {channel}")
for playlist in playlists:
    url = f"https://{host}/c/{urllib.parse.quote(product.group(1), safe='')}/{urllib.parse.quote(playlist, safe='')}"
    with get(url) as r:
        (ok if r.status == 200 else fail)(f"playlist page by name: {playlist} ({r.status})")

if failed:
    sys.exit(f"{len(failed)} check(s) failed: the Tube demo is not what the seed files. See /var/log/kiosk-tube-seed.log on the kiosk.")
print("Every seeded video is listed, plays from storage and embeds; the channel and playlist pages answer by name; the configured channels are noindex.")
PY
