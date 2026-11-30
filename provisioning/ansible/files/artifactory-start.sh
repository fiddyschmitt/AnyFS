#!/bin/bash
# The AnyFS lab's Artifactory, answering (provisioning/artifactory/README.md): waits for its readiness, and where its
# router has given up on the access service, starts the container again, up to so many starts in all. Artifactory is a
# dozen services in one container; the router waits about five minutes for the access service and then exits for good,
# and nothing starts it again. On a PC busy with other work a start can be slower than that (17-Nov-2026). Runs as root
# in the VM; the playbook and the smoke test both call it.
#
#   artifactory-start.sh http://127.0.0.1:8082 [starts]
set -uo pipefail

url=$1
starts=${2:-4}
ready() { [[ $(curl -s -m 10 -o /dev/null -w '%{http_code}' "$url/artifactory/api/v1/system/readiness" || true) == 200 ]]; }

for start in $(seq 1 "$starts"); do
    since=$(docker inspect --format '{{.State.StartedAt}}' artifactory)
    # twenty minutes for one start at the most, the router's failure ending it sooner
    for _ in $(seq 1 120); do
        if ready; then
            echo "Artifactory answers (start $start)"
            exit 0
        fi

        # (the log read whole first: a grep that has found its line stops reading, and with pipefail the pipe's
        # failure then read as "not found", so a start the router had given up on was waited out all the same)
        if grep -q 'jfrou.*FATAL' <<<"$(docker logs --since "$since" artifactory 2>&1)"; then
            break
        fi

        sleep 10
    done

    if [[ $start -lt $starts ]]; then
        echo "start $start: the router gave up on the access service (or twenty minutes passed); starting Artifactory again"
        docker restart artifactory >/dev/null
    fi
done

echo "Artifactory did not answer in $starts starts"
exit 1
