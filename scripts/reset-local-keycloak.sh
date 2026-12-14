#!/usr/bin/env bash
# Removes the local Keycloak data kept with Keycloak:PersistData, so the next start of the Aspire host
# imports the realms again. The database is recreated and seeded at every start.
set -euo pipefail

docker volume rm --force accessqr-keycloak-data >/dev/null
echo "Local Keycloak data removed; start the Aspire host to import the realms and the seed again."
