#!/usr/bin/env bash
set -euo pipefail

script_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
sandbox=$(mktemp -d)
trap 'rm -rf -- "$sandbox"' EXIT
git -C "$sandbox" init --quiet

stage_sample() {
    local sample=$1 target=$2
    mkdir -p -- "$sandbox/$(dirname -- "$target")"
    cp -- "$script_dir/rule-samples/$sample" "$sandbox/$target"
    git -C "$sandbox" add --force -- "$target"
}

expect_failure() {
    local sample=$1 target=$2 rule=$3 output status=0
    stage_sample "$sample" "$target"
    output=$(cd -- "$sandbox" && "$script_dir/check-rules.sh" 2>&1) || status=$?
    if [[ $status != 1 || $output != "$target:"[0-9]*": $rule:"* ]]; then
        printf 'Self-test expected %s to fail for %s (exit %s):\n%s\n' "$target" "$rule" "$status" "$output" >&2
        exit 1
    fi
    printf '%s\n' "$output"
    git -C "$sandbox" rm --force --quiet -- "$target"
}

stage_sample Comments.cs src/SelfTest/Comments.cs
(
    cd -- "$sandbox"
    GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=grep.column GIT_CONFIG_VALUE_0=true "$script_dir/check-rules.sh"
)
printf 'src/SelfTest/Comments.cs: comment-only lines accepted.\n'

expect_success() {
    local sample=$1 target=$2
    stage_sample "$sample" "$target"
    (cd -- "$sandbox" && python3 -c 'import subprocess, sys; subprocess.run([sys.argv[1]], check=True, timeout=10)' "$script_dir/check-rules.sh")
    printf '%s: accepted by rule checks.\n' "$target"
    git -C "$sandbox" rm --force --quiet -- "$target"
}

expect_success appsettings-nested.sample.json appsettings.NestedSelfTest.json
expect_success realm-policy.sample.json keycloak/policy-selftest-realm.json
expect_success appsettings-containers.sample.json appsettings.ContainersSelfTest.json
expect_failure appsettings.sample.json appsettings.SelfTest.json secrets
expect_failure appsettings-pwd.sample.json appsettings.PwdSelfTest.json secrets
expect_failure appsettings-number.sample.json appsettings.NumberSelfTest.json secrets
expect_failure appsettings-array-string.sample.json appsettings.ArrayStringSelfTest.json secrets
expect_failure appsettings-array-number.sample.json appsettings.ArrayNumberSelfTest.json secrets
expect_failure env.sample .env secrets
expect_failure realm.sample.json keycloak/selftest-realm.json secrets
expect_failure Utc.cs src/SelfTest/Utc.cs utc
expect_failure Guid.cs src/SelfTest/Guid.cs guid-v7
expect_failure Csv.cs src/SelfTest/Csv.cs csv
printf 'Rule self-tests passed.\n'
