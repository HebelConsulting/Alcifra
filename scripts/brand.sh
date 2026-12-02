#!/usr/bin/env bash
# The brand's values for shell scripts and workflows (ADR 0994): source it, then use the BRAND_* variables.
#
#   source scripts/brand.sh
#   echo "$BRAND_FILE_STEM-$version-x64.dmg"
#
# One reader of brand/brand.json for every script, so no script parses the file its own way. That file is a POINTER
# (ADR 1124, pointer-only since ADR 1126) — {"brand": "<dir relative to brand/>"} — naming the ONE source directory
# the brand lives in (brand/alcifra/ in the product, tools/brands/<slug>/ in an edition); a full brand document there
# is refused. BRAND_DIR/BRAND_FILE/BRAND_ASSETS_DIR say where the source is, for scripts that need files. Fails
# loudly on a missing/broken pointer or a missing field: a package named "-1.2.0-x64.dmg" is worse than a failed
# build.
_brand_file="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/brand/brand.json"
# Captured BEFORE it is evaluated: `eval "$(reader)"` evaluates an empty string successfully when the reader fails,
# which is how a missing python3 once surfaced only as "BRAND_FILE_STEM: unbound variable" a line later.
if ! command -v python3 >/dev/null 2>&1; then
  echo "error: scripts/brand.sh needs python3 to read $_brand_file (install it with the host's package manager)" >&2
  return 1 2>/dev/null || exit 1
fi
if ! _brand_values="$(python3 -I - "$_brand_file" <<'PY'
import json, os, pathlib, shlex, sys

brand_file = pathlib.Path(sys.argv[1]).resolve()
brand_dir = brand_file.parent
repo_root = brand_dir.parent
brand = json.loads(brand_file.read_text())

# The pointer rules are shared by three readers (this one, Directory.Build.props and Alcifra.Theming.BrandSource,
# ADR 1124, pointer-only since ADR 1126): the value is relative to brand/; the target must stay inside the
# repository; it must contain a brand document (never another pointer); a full brand document at brand/brand.json is
# refused.
if not (isinstance(brand, dict) and "brand" in brand):
    sys.exit(f"{brand_file}: a full brand document; it must be a pointer {{'brand': '<dir relative to brand/>'}} "
             "naming its source directory (ADR 1126)")
if set(brand) != {"brand"} or not isinstance(brand["brand"], str) or not brand["brand"]:
    sys.exit(f"{brand_file}: a brand pointer must be exactly {{'brand': '<dir relative to brand/>'}} (ADR 1126)")
value = brand["brand"]
if pathlib.Path(value).is_absolute():
    sys.exit(f"{brand_file}: the brand pointer must be relative to brand/, not {value!r} (ADR 1126)")
target = (brand_dir / value).resolve()
if os.path.commonpath([str(repo_root), str(target)]) != str(repo_root):
    sys.exit(f"{brand_file}: the brand pointer {value!r} leaves the repository (ADR 1126)")
target_file = target / "brand.json"
if not target_file.is_file():
    sys.exit(f"{brand_file}: the brand pointer {value!r} holds no brand.json — an edition needs the core sync "
             "that carries tools/brands/<slug>/ (ADR 1126)")
brand = json.loads(target_file.read_text())
if isinstance(brand, dict) and "brand" in brand:
    sys.exit(f"{brand_file}: the brand pointer {value!r} names another pointer; it must name a brand document "
             "(ADR 1126)")
brand_dir = target

if "fileStem" not in brand:
    sys.exit(f"{brand_dir}/brand.json: the brand source has no fileStem")

distribution = brand["distribution"]
values = {
    "BRAND_DIR": str(brand_dir),
    "BRAND_FILE": str(brand_dir / "brand.json"),
    "BRAND_ASSETS_DIR": str(brand_dir / "assets"),
    "BRAND_NAME": brand["name"],
    "BRAND_FILE_STEM": brand["fileStem"],
    "BRAND_PUBLISHER": brand["publisher"],
    "BRAND_BUNDLE_ID": distribution["bundleId"],
    "BRAND_IMAGE_REGISTRY": distribution["imageRegistry"],
    "BRAND_DELIVERY_REGISTRY": distribution.get("deliveryRegistry") or distribution["imageRegistry"],
    "BRAND_IMAGE_NAME": distribution["imageName"],
    "BRAND_CHART_NAME": distribution["chartName"],
    "BRAND_RELEASE_REPOSITORY": distribution["releaseRepository"],
    "BRAND_DEMO_DOMAIN": distribution["domains"]["demo"],
}
# The credit is null in an edition that is not white-labelled (ADR 0995), so it alone may be empty.
values["BRAND_CREDIT"] = brand["credit"] or ""
for key, value in values.items():
    if not value and key != "BRAND_CREDIT":
        sys.exit(f"brand/brand.json: {key} is empty")
    print(f"{key}={shlex.quote(value)}")
PY
)"; then
  echo "error: could not read the brand from $_brand_file" >&2
  return 1 2>/dev/null || exit 1
fi
eval "$_brand_values"
unset _brand_file _brand_values
