# The Artifactory lab machine

`anyfs-art-1` (192.168.0.77) runs JFrog Container Registry in Docker on Debian 13, with its PostgreSQL. The Artifactory
source (spec 7.13) reads from it. It signs people in with its own users: there is no domain here.

JFrog Container Registry is the free edition built on Artifactory's own code. It has what the source uses on a licensed
server and the open-source edition lacks: the query language, the file list call and the access service's tokens. It
holds Generic repositories besides the container ones, which is all the tests need. It asks for no licence key and no
sign-up.

What it keeps for a licensed server are the REST calls that make repositories, users and permissions: they answer
"available only in Artifactory Pro", and the access service's own answer 403. Its pages make all three all the same, so
the setup asks what the pages ask (below), and the lab is still set up without anyone clicking through a page.

## Building it

```powershell
vagrant up anyfs-art-1
```

About three quarters of an hour the first time, most of it Debian's updates and the two images (about 2.3 GB). The
playbook (`ansible/tasks/artifactory.yml`) does these steps:
- installs Docker, curl and jq;
- writes Artifactory's own configuration (`templates/artifactory-system.yaml.j2`: its database, its heap, no first-run
  wizard), its master and join keys, the Compose file (`templates/artifactory-compose.yml.j2`) and the values the
  scripts read (`/root/.artifactory-lab.env`);
- starts the containers and waits for Artifactory to answer (`files/artifactory-start.sh`), starting it again where it
  does not (below);
- sets it up (`files/artifactory-setup.sh`): an administrator's token (from Artifactory's own token call with the
  administrator's user name and password: the access service's calls take a token), the licence terms, the
  administrator's password, the base address, the repositories, the tester and what it may read, the tester's tokens;
- seeds the repositories (`files/artifactory-seed.sh`).

Each step looks before it makes, so `vagrant provision anyfs-art-1` changes nothing that is already right.

**What the setup asks.** The REST API where this edition answers it, and the pages' own calls for the rest. Those are
under `/artifactory/ui/`, take the administrator's token as a bearer, and are nobody's documented API: they were found
by asking the lab's 7.161.26 (30-Nov-2026), and a later release may want them otherwise.

| What | Call |
|---|---|
| The administrator's token | `POST artifactory/api/security/token`, with the user name and password |
| The licence terms | `POST ui/jcr/eula/accept`: this edition serves nothing until they are accepted |
| The base address | `PUT artifactory/api/system/configuration/baseUrl`, as on any edition |
| A repository | `POST ui/admin/repositories`, a model of the kind (`localRepoConfig`, `remoteRepoConfig`, `virtualRepoConfig`) whose parts the setup takes from the server's own defaults (`GET ui/admin/repositories/defaultvalues`) |
| The administrator's password | `PUT ui/users/admin`. With the password it ships with, the administrator signs in to the token call and to nothing else (403) |
| The tester | `POST ui/users` |
| A permission | `POST ui/permissiontargets`; one taken away, `POST ui/permissiontargets/delete`. The actions are `read`, `annotate`, `upload` (the right to put a file), `delete` and `manage`. A name the server does not know is dropped and the answer is "created" all the same, so the setup reads back what was kept |
| Reading without a sign-in | `GET` and `PUT ui/securityconfig` |
| The tester's tokens | `POST access/api/v1/tokens`, with the administrator's token |

**The pages' sign-in is slow here.** The lab's pages took from one to three minutes to sign a person in (their call
`ui/api/v1/ui/auth/login`: 181 seconds on 1-Dec-2026), and as long over a token they had not seen. That is the pages'
service, not Artifactory: the REST API and the access service answer in hundredths of a second meanwhile. The live test
of the web session signs in at the page as a person would, and waits that long.

**A start on a busy PC.** Artifactory is a dozen services in one container, five of them Java, and they start together;
the router waits about five minutes for the access service and then exits for good, and nothing starts it again. On
17-Nov-2026 the PC was busy with other work (12 threads, 7 of them taken) and most starts failed so: the access service
took from 108 to 413 seconds to start. So:
- the Java services compile with the quick compiler alone and collect garbage on two threads at most
  (`artifactory.java_options` in settings.yml, as `JAVA_TOOL_OPTIONS`), and the VM has 8 CPUs;
- three services the lab has no use for do not start (`JF_JFBUS_ENABLED`, `JF_TOPOLOGY_ENABLED`, `JF_EVENT_ENABLED`:
  the message bus and the topology service, both Java and among the slowest to start, and the webhooks' event service);
- the playbook makes the master and join keys a first start would otherwise wait for;
- the router does not wait for the frontend (the pages) before it answers the REST API, which is all the tests use: the
  frontend gives up on Artifactory after 300 tries, a slow start outlasts that, and the REST API then answered 503 for
  good. The pages come up with the rest when a start is quick enough;
- `files/artifactory-start.sh` watches a start and starts the container again where the router has given up, four starts
  in all from the playbook, three from the smoke test after a boot.

Starting it with nothing else heavy running on the PC is the surest way.

## What it holds (settings.yml, `artifactory:`)

| | |
|---|---|
| Server | `http://192.168.0.77:8082` (the pages at `/ui`, the REST API at `/artifactory`), `releases-docker.jfrog.io/jfrog/artifactory-jcr:7.161.26`, pinned: the last release JFrog published without a sign-in |
| Database | `postgres:17.10-alpine`, as JFrog's own Compose file for that release; not reachable from the LAN |
| Accounts | `admin`, the administrator (the setup's and the seed's); the tester `art_user`, an ordinary user. Their passwords are in settings.yml; the tester's tokens, which the server makes, are written by the setup to `provisioning/artifactory/secrets/` (ignored by git): `tester.token` (an access token, which names its account) and `tester.reference-token` (a short one, which does not) |
| Anyone | Reading without a sign-in is on, and reaches `anyfs-public-local` alone |

| Repository | Kind | Holds |
|---|---|---|
| `anyfs-generic-local` | local | what the tests read: documents, a megabyte's file and one of fifty, an empty file, an empty folder, a Maven layout, a deep path, names an address must escape, names in other scripts, names that differ only in case, and whichever of the names Windows refuses Artifactory takes (the seed says which it does not: 7.161.26 refused the five with `"`, `?`, `*`, `|` and `\`) |
| `anyfs-big-local` | local | `big_files` small files (20,000) as a build server leaves them, for a walk's timing |
| `anyfs-remote` | remote | this server's own `anyfs-generic-local` as another server's; three files fetched through it are in its cache |
| `anyfs-virtual` | virtual | the local and the remote as one |
| `anyfs-hidden-local` | local | one file; the tester may not see it |
| `anyfs-public-local` | local | two files anyone may read |
| `anyfs-empty-local` | local | nothing |
| `anyfs-scratch-local` | local | what the live tests put and delete: the tester may write here |

The setup removes the permission Artifactory ships with that lets every account read everything, so an account reads
only what the lab grants it.

The values in settings.yml are throwaway, for this lab only. SSH in as the other Linux machines are reached:
`ssh -i ~/.ssh/anyfs_lab_ed25519 user@192.168.0.77`. The server's log: `sudo docker logs artifactory`.

Halt it when the session's lab work is done (`vagrant halt anyfs-art-1`): it takes 6 GB.
