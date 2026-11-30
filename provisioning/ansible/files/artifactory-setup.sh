#!/bin/bash
# The AnyFS lab's Artifactory setup (provisioning/artifactory/README.md): an administrator's token, the licence terms,
# the administrator's password, the base address, the repositories, the tester and what it may read, the tester's tokens.
# Each step looks before it makes, so a re-run changes nothing; it says "made" for what it made, and never prints a token
# or a password. Runs as root in the VM once Artifactory answers.
#
#   artifactory-setup.sh /root/.artifactory-lab.env
set -euo pipefail

while IFS='=' read -r key value; do
    [[ -z "$key" || "$key" == \#* ]] && continue
    export "$key=$value"
done < "$1"

state=/root/.artifactory-lab
mkdir -p "$state" "$SECRETS"
chmod 700 "$state"
api="$ART_URL/artifactory/api"
access="$ART_URL/access/api"

# The pages' own calls. JFrog Container Registry answers the REST calls that make a repository, a user or a permission
# with "available only in Artifactory Pro", and the access service's with 403: its pages make all three all the same,
# through these, which take the administrator's token as the pages' session does (found by asking, 30-Nov-2026: the
# README says which call does what).
ui="$ART_URL/artifactory/ui"

say() { echo "$*"; }
code() { curl -s -o /dev/null -w '%{http_code}' "$@"; }

# --- the administrator's token ----------------------------------------------------------------------------------------
# The access service's calls (users, permissions, tokens) take a token, not a user name and password. Artifactory's own
# token call (api/security/token, deprecated since 7.117 and still there in 7.161) takes the administrator's user name and
# password and asks the access service for one: the lab's, which does not expire. With the lab's password, or before
# that is set, the one Artifactory ships with. (The access service's bootstrap file, generate.token.json, is read at a
# start only, and the token it makes is gone a minute later: a start here takes longer than that.)
admin_token="$state/admin.token"
token_works() { [[ -s "$1" ]] && [[ $(code -H "Authorization: Bearer $(cat "$1")" "$api/system/version") == 200 ]]; }

if ! token_works "$admin_token"; then
    long=""
    for password in "$ADMIN_PASSWORD" password; do
        long=$(curl -s -u "$ADMIN_USER:$password" --data-urlencode "grant_type=client_credentials" --data-urlencode "username=$ADMIN_USER" \
            --data-urlencode "scope=applied-permissions/admin" --data-urlencode "expires_in=0" "$api/security/token" | jq -r '.access_token // empty' 2>/dev/null || true)
        [[ -n "$long" ]] && break
    done
    [[ -n "$long" ]] || { say "Artifactory gave no administrator's token for $ADMIN_USER, with the lab's password or the one it ships with"; exit 1; }
    umask 077
    printf '%s' "$long" > "$admin_token"
    say "made the administrator's token"
fi
auth=(-H "Authorization: Bearer $(cat "$admin_token")")
json=(-H 'Content-Type: application/json')

# --- the licence terms -----------------------------------------------------------------------------------------------
# JFrog Container Registry serves nothing until its terms are accepted (the first-run wizard's first page)
if [[ $(code "${auth[@]}" "$api/repositories") != 200 ]]; then
    accepted=$(code -X POST "${auth[@]}" "$ART_URL/artifactory/ui/jcr/eula/accept")
    say "made: the licence terms accepted ($accepted)"
    [[ $(code "${auth[@]}" "$api/repositories") == 200 ]] || { say "the repositories still do not list"; exit 1; }
fi

# --- the administrator's password, the base address -------------------------------------------------------------------
# (the one it ships with signs in to nothing but the token call above: the server answers 403 until it is changed)
if [[ $(code -u "$ADMIN_USER:$ADMIN_PASSWORD" "$api/repositories") != 200 ]]; then
    changed=$(jq -n --arg u "$ADMIN_USER" --arg p "$ADMIN_PASSWORD" '{name: $u, email: ($u + "@anyfs.lab"), admin: true, profileUpdatable: true,
        internalPasswordDisabled: false, disableUIAccess: false, password: $p, retypePassword: $p}' | code -X PUT "${auth[@]}" "${json[@]}" --data-binary @- "$ui/users/$ADMIN_USER")
    say "made: the administrator's password changed from the one it ships with ($changed)"
    [[ $(code -u "$ADMIN_USER:$ADMIN_PASSWORD" "$api/repositories") == 200 ]] || { say "the administrator does not sign in with the lab's password"; exit 1; }
fi
# (read whole first: a grep that has found its line stops reading, and the pipe's failure then read as "not there")
configuration=$(curl -s "${auth[@]}" "$api/system/configuration")
if ! grep -qF "<urlBase>$BASE_URL</urlBase>" <<<"$configuration"; then
    based=$(code -X PUT "${auth[@]}" -H 'Content-Type: text/plain' --data "$BASE_URL" "$api/system/configuration/baseUrl")
    say "made: the base address $BASE_URL ($based)"
fi

# --- the repositories ------------------------------------------------------------------------------------------------
# As the pages make one: a model of four parts, the parts the pages leave as they come taken from the server's own
# defaults (ui/admin/repositories/defaultvalues), so a later release's new settings come with it.
have=$(curl -s "${auth[@]}" "$api/repositories" | jq -r '.[].key')
defaults=$(curl -s "${auth[@]}" "$ui/admin/repositories/defaultvalues")
[[ $(jq -r '.defaultModels.localBasic.includesPattern // empty' <<<"$defaults") == '**/*' ]] || { say "the server gave no defaults for a repository"; exit 1; }

# $1 its key, $2 what it is for, $3 the model
repository() {
    local key=$1 made
    grep -qx "$key" <<<"$have" && return 0
    made=$(code -X POST "${auth[@]}" "${json[@]}" --data "$3" "$ui/admin/repositories")
    say "made the repository $key ($made)"
    [[ $made == 200 || $made == 201 ]]
}
# $1 its key, $2 what it is for, $3 Generic or Docker
local_repository() {
    repository "$1" "$2" "$(jq -n --argjson d "$defaults" --arg key "$1" --arg what "$2" --arg kind "$3" '$d.defaultModels as $m |
        {type: "localRepoConfig", general: {repoKey: $key},
         basic: ($m.localBasic + {publicDescription: $what, layout: "simple-default"}),
         advanced: ($m.localAdvanced + {propertySets: [], downloadRedirectConfig: {enabled: false}}),
         typeSpecific: (($m[$kind | ascii_downcase] // {}) + {repoType: $kind}), replications: []}')"
}
local_repository anyfs-generic-local "What the tests read" Generic
local_repository anyfs-big-local "Many small files, for a walk" Generic
local_repository anyfs-hidden-local "Kept from the tester" Generic
local_repository anyfs-public-local "Open to anyone" Generic
local_repository anyfs-empty-local "Nothing in it" Docker
local_repository anyfs-scratch-local "What the live tests put and delete" Generic
# a remote repository of this server's own files: what it has fetched is in anyfs-remote-cache
remote_is="The lab's own files, as another server's"
repository anyfs-remote "$remote_is" "$(jq -n --argjson d "$defaults" --arg u "$ADMIN_USER" --arg p "$ADMIN_PASSWORD" --arg what "$remote_is" \
    --arg url "http://localhost:8082/artifactory/anyfs-generic-local/" '$d.defaultModels as $m |
    {type: "remoteRepoConfig", general: {repoKey: "anyfs-remote"},
     basic: ($m.remoteBasic + {url: $url, publicDescription: $what, layout: "simple-default"}),
     advanced: ($m.remoteAdvanced + {network: ($m.network + {username: $u, password: $p}), cache: $m.cache}),
     typeSpecific: ($m.generic + {repoType: "Generic"})}')"
repository anyfs-virtual "The local and the remote as one" "$(jq -n --argjson d "$defaults" '$d.defaultModels as $m |
    {type: "virtualRepoConfig", general: {repoKey: "anyfs-virtual"},
     basic: ($m.virtualBasic + {publicDescription: "The local and the remote as one", layout: "simple-default",
        selectedRepositories: [{repoName: "anyfs-generic-local", type: "local"}, {repoName: "anyfs-remote", type: "remote"}]}),
     advanced: $m.virtualAdvanced, typeSpecific: {repoType: "Generic"}}')"

# --- who may read what -----------------------------------------------------------------------------------------------
# Artifactory ships with a permission that lets everyone read everything: without it, only what is granted below
for shipped in Anything "Any Remote"; do
    if [[ $(code "${auth[@]}" "$ui/permissiontargets/${shipped// /%20}") == 200 ]]; then
        gone=$(jq -n --arg n "$shipped" '{permissionTargetNames: [$n]}' | code -X POST "${auth[@]}" "${json[@]}" --data-binary @- "$ui/permissiontargets/delete")
        say "made: the shipped permission $shipped removed ($gone)"
    fi
done

if [[ $(code "${auth[@]}" "$ui/users/$TESTER_USER") != 200 ]]; then
    made=$(jq -n --arg u "$TESTER_USER" --arg p "$TESTER_PASSWORD" '{name: $u, email: ($u + "@anyfs.lab"), password: $p, retypePassword: $p, admin: false,
        profileUpdatable: true, internalPasswordDisabled: false, disableUIAccess: false, groups: [], userGroups: []}' |
        code -X POST "${auth[@]}" "${json[@]}" --data-binary @- "$ui/users")
    say "made the user $TESTER_USER ($made)"
    [[ $made == 200 || $made == 201 ]]
fi

# $1 the permission's name, $2 the user, $3 what it may do there (read, or read,upload,delete: the pages' names, where
# "upload" is the right to put a file, called deploy or write elsewhere), then the repositories. The pages' call drops a
# name it does not know and says "created" all the same, so what the server kept is read back: a permission kept with
# other actions than these is made again, and one that will not keep them stops the setup.
kept_actions() { curl -s "${auth[@]}" "$ui/permissiontargets/$1" | jq -r --arg u "$2" '[.repoPermission.userPermissionActions[]? | select(.principal == $u) | .actions[]] | sort | join(",")'; }
permission() {
    local name=$1 user=$2 may=$3 body made wanted kept
    shift 3
    wanted=$(tr ',' '\n' <<<"$may" | sort | paste -sd, -)
    if [[ $(code "${auth[@]}" "$ui/permissiontargets/$name") == 200 ]]; then
        [[ $(kept_actions "$name" "$user") == "$wanted" ]] && return 0
        made=$(jq -n --arg n "$name" '{permissionTargetNames: [$n]}' | code -X POST "${auth[@]}" "${json[@]}" --data-binary @- "$ui/permissiontargets/delete")
        say "made: the permission $name, kept with other actions, removed ($made)"
    fi
    body=$(jq -n --arg n "$name" --arg u "$user" --arg may "$may" --args '{name: $n, repoPermission: {userPermissionActions: [{principal: $u, actions: ($may | split(","))}],
        groupPermissionActions: [], repoKeys: $ARGS.positional, includePatterns: ["**"], excludePatterns: []}}' "$@")
    made=$(code -X POST "${auth[@]}" "${json[@]}" --data "$body" "$ui/permissiontargets")
    say "made the permission $name ($made)"
    [[ $made == 200 || $made == 201 ]] || return 1
    kept=$(kept_actions "$name" "$user")
    [[ $kept == "$wanted" ]] || { say "the permission $name was kept with $kept where $wanted was asked"; return 1; }
}
permission anyfs-lab-read "$TESTER_USER" read anyfs-generic-local anyfs-big-local anyfs-public-local anyfs-empty-local anyfs-remote
permission anyfs-lab-scratch "$TESTER_USER" read,upload,delete anyfs-scratch-local
permission anyfs-lab-public anonymous read anyfs-public-local

# anyone may read what is open to anyone: the repository above, and nothing else
security=$(curl -s "${auth[@]}" "$ui/securityconfig")
if [[ $(jq -r '.anonAccessEnabled' <<<"$security") != true ]]; then
    opened=$(jq '.anonAccessEnabled = true' <<<"$security" | code -X PUT "${auth[@]}" "${json[@]}" --data-binary @- "$ui/securityconfig")
    say "made: reading without a sign-in allowed ($opened)"
fi

# --- the tester's tokens ---------------------------------------------------------------------------------------------
# An access token (a signed one, which names the account) and a reference token (a short one, which does not): the two
# kinds a person can hold. Kept on the PC, in the folder git ignores.
tester_token="$SECRETS/tester.token"
tester_reference="$SECRETS/tester.reference-token"
reads_as_tester() { [[ -s "$1" ]] && [[ $(code -H "Authorization: Bearer $(cat "$1")" "$api/repositories") == 200 ]]; }
if ! reads_as_tester "$tester_token" || ! reads_as_tester "$tester_reference"; then
    answer=$(curl -s "${auth[@]}" --data-urlencode "username=$TESTER_USER" --data-urlencode "scope=applied-permissions/user" --data-urlencode "expires_in=0" \
        --data-urlencode "include_reference_token=true" --data-urlencode "description=anyfs-lab tester" "$access/v1/tokens")
    token=$(jq -r '.access_token // empty' <<<"$answer")
    reference=$(jq -r '.reference_token // empty' <<<"$answer")
    [[ -n "$token" ]] || { say "the access service gave the tester no token"; exit 1; }
    umask 077
    printf '%s' "$token" > "$tester_token"
    printf '%s' "$reference" > "$tester_reference"
    say "made the tester's tokens (tester.token, tester.reference-token)"
fi

say "set up: Artifactory $(curl -s "${auth[@]}" "$api/system/version" | jq -r .version) at $BASE_URL"
