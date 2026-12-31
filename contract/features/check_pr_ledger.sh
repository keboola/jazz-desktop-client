#!/usr/bin/env bash
# Usage: check_pr_ledger.sh <pr-title> <comma-separated-labels> <file-with-changed-paths>
# A `feat` pull request must change contract/features/features.json (ADR 0005) unless it carries
# the `parity:none` label. Other pull requests pass.
set -euo pipefail

title=$1 labels=$2 changed=$3
ledger=contract/features/features.json

if ! [[ $title =~ ^feat(\(|:|!) ]]; then
  echo "Not a feat pull request; no ledger change required."
  exit 0
fi
if grep -qxF "$ledger" "$changed"; then
  echo "feat pull request updates $ledger."
  exit 0
fi
if [[ ",$labels," == *",parity:none,"* ]]; then
  echo "::notice::feat pull request without a ledger change, accepted by the parity:none label."
  exit 0
fi
echo "::error::A feat pull request must update $ledger: mark the capability shipped on this client" \
  "and record the other client's status (planned with its gap, or accepted-divergence with an ADR)." \
  "If the change adds no user- or fleet-visible capability, add the parity:none label. See docs/adr/0005-platform-parity.md."
exit 1
