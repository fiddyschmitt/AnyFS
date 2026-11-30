#!/bin/bash
# The AnyFS lab's Artifactory seed (provisioning/artifactory/README.md): the files in each repository that the Artifactory
# source's tests read. Each repository is seeded once (a marker under /root/.artifactory-lab says so); it says "made" for
# what it made. A name Artifactory refuses is said and left out. Runs as root in the VM after artifactory-setup.sh.
#
#   artifactory-seed.sh /root/.artifactory-lab.env
set -euo pipefail

while IFS='=' read -r key value; do
    [[ -z "$key" || "$key" == \#* ]] && continue
    export "$key=$value"
done < "$1"

state=/root/.artifactory-lab
token=$(cat "$state/admin.token")
auth=(-H "Authorization: Bearer $token")
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

say() { echo "$*"; }

# a path as an address takes it: each segment escaped (a space, +, #, ; and % are parts of names here)
escaped() { jq -rn --arg s "$1" '$s | split("/") | map(@uri) | join("/")'; }

# $1 repository, $2 path in it, $3 the file to put there
put() {
    local code
    code=$(curl -s -o /dev/null -w '%{http_code}' "${auth[@]}" -T "$3" "$ART_URL/artifactory/$1/$(escaped "$2")")
    [[ $code == 201 ]] || say "Artifactory would not take $1/$2 ($code)"
}

seeded() { [[ -e "$state/seeded-$1" ]]; }
done_with() { : > "$state/seeded-$1"; say "made the files of $2"; }

# --- the files ---------------------------------------------------------------------------------------------------------
f="$work/files"
mkdir -p "$f"
printf '# Docs\n\nRead me.\n' > "$f/README.md"
printf '# Guide\n\nStep one.\n' > "$f/guide.md"
base64 -d > "$f/logo.png" <<'PNG'
iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAFklEQVR4nGP8z8DAwMDAxMDAwMDAAAANHQEDasKb6QAAAABJRU5ErkJggg==
PNG
: > "$f/empty.txt"
printf 'a name\n' > "$f/name.txt"
# deterministic, for the tests' hashes: a megabyte and a bit, and fifty for the reads from an offset
# (the writer is cut off when enough has been read, which is its end here and no failure of the script's)
{ yes 'AnyFS Artifactory lab file 0123456789abcdef' || true; } | head -c 1048653 > "$f/large.bin"
{ yes 'AnyFS Artifactory lab large file 0123456789abcdef' || true; } | head -c 52428800 > "$f/large-50m.bin"
printf 'PK\003\004 not a real jar: app %s\n' 1.0 > "$f/app-1.0.jar"
printf 'PK\003\004 not a real jar: app %s\n' 1.1 > "$f/app-1.1.jar"
printf '<project><modelVersion>4.0.0</modelVersion><groupId>org.acme</groupId><artifactId>app</artifactId><version>1.0</version></project>\n' > "$f/app-1.0.pom"
printf '<project><modelVersion>4.0.0</modelVersion><groupId>org.acme</groupId><artifactId>app</artifactId><version>1.1</version></project>\n' > "$f/app-1.1.pom"

# --- anyfs-generic-local: what the tests read ---------------------------------------------------------------------------
if ! seeded generic-1; then
    r=anyfs-generic-local
    put $r README.md "$f/README.md"
    put $r docs/guide.md "$f/guide.md"
    put $r docs/images/logo.png "$f/logo.png"
    put $r docs/large.bin "$f/large.bin"
    put $r docs/empty.txt "$f/empty.txt"
    put $r big/large-50m.bin "$f/large-50m.bin"
    put $r org/acme/app/1.0/app-1.0.jar "$f/app-1.0.jar"
    put $r org/acme/app/1.0/app-1.0.pom "$f/app-1.0.pom"
    put $r org/acme/app/1.1/app-1.1.jar "$f/app-1.1.jar"
    put $r org/acme/app/1.1/app-1.1.pom "$f/app-1.1.pom"
    put $r deep/a/b/c/d/e/f/g/file.txt "$f/name.txt"
    # names an address has to escape, names in other scripts, names that differ only in case
    for name in 'with space.txt' 'plus+sign.txt' 'hash#tag.txt' 'semi;colon.txt' 'percent%done.txt' 'amp&ersand=.txt' 'ünïcödé ☃.txt' '日本語.txt' \
        'Twin.txt' 'twin.txt' "it's.txt" '@scope' '~tilde.txt' '[brackets].txt' '{braces}.txt' 'comma,name.txt'; do
        put $r "names/$name" "$f/name.txt"
    done
    put $r Names/in-the-other-case.txt "$f/name.txt"
    # names Windows refuses: Artifactory may refuse some of them too, and says so here
    for name in 'colon:name.txt' 'quote"name.txt' 'question?.txt' 'star*.txt' 'pipe|name.txt' 'less<more>.txt' 'back\slash.txt' 'trailing.dot.' 'trailing space ' 'CON' 'nul.txt'; do
        put $r "windows/$name" "$f/name.txt"
    done
    # a folder with nothing in it
    curl -s -o /dev/null "${auth[@]}" -X PUT "$ART_URL/artifactory/$r/empty-folder/"
    done_with generic-1 $r
fi

# --- anyfs-hidden-local and anyfs-public-local -------------------------------------------------------------------------
if ! seeded hidden-1; then
    put anyfs-hidden-local secret.txt "$f/name.txt"
    done_with hidden-1 anyfs-hidden-local
fi
if ! seeded public-1; then
    put anyfs-public-local public.txt "$f/name.txt"
    put anyfs-public-local pub/README.md "$f/README.md"
    done_with public-1 anyfs-public-local
fi

# --- anyfs-remote: fetched through it, so they are in its cache -----------------------------------------------------------
if ! seeded remote-1; then
    for path in README.md docs/guide.md org/acme/app/1.0/app-1.0.jar; do
        code=$(curl -s -o /dev/null -w '%{http_code}' "${auth[@]}" "$ART_URL/artifactory/anyfs-remote/$path")
        [[ $code == 200 ]] || say "anyfs-remote did not fetch $path ($code)"
    done
    done_with remote-1 "anyfs-remote's cache"
fi

# --- anyfs-big-local: many small files, as a build server leaves them -----------------------------------------------------
# group-NN/artifact-NN/1.0.N/ with ten files each, BIG_FILES in all, put sixteen at a time by one curl
if ! seeded "big-$BIG_FILES"; then
    b="$work/big"
    mkdir -p "$b"
    config="$work/big.curl"
    : > "$config"
    n=0
    for g in $(seq -w 1 99); do
        for a in $(seq -w 1 20); do
            for v in 0 1 2 3 4; do
                for i in 0 1 2 3 4 5 6 7 8 9; do
                    [[ $n -ge $BIG_FILES ]] && break 4
                    path="group-$g/artifact-$a/1.0.$v/artifact-$a-1.0.$v-part$i.txt"
                    printf '%s\n' "$path" > "$b/$n"
                    printf 'next\nupload-file = "%s"\nurl = "%s/artifactory/anyfs-big-local/%s"\nheader = "Authorization: Bearer %s"\noutput = "/dev/null"\n' "$b/$n" "$ART_URL" "$path" "$token" >> "$config"
                    n=$((n + 1))
                done
            done
        done
    done
    chmod 600 "$config"
    curl -s --parallel --parallel-max 16 -K "$config" || say "some of anyfs-big-local's files were not taken"
    done_with "big-$BIG_FILES" "anyfs-big-local ($n files)"
fi

say "seeded"
