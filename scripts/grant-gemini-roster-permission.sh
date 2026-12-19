#!/usr/bin/env bash
# Lets a tenant's Meterist service account read the Gemini Enterprise licence roster (who holds a
# Gemini licence), by creating a one-permission custom role in the Google Cloud project that owns
# the Gemini Enterprise app and binding the service account to it.
#
# The same thing as Grant-GeminiRosterPermission.ps1, for a bash shell (WSL, Git Bash, Cloud Shell).
#
# The roster calls Discovery Engine's userLicenses.list, which needs the single permission
# discoveryengine.userStores.listUserLicenses. Google ships no read-only role that contains it (only
# admin and editor roles do), so this creates a custom role with just that permission and binds the
# service account to it, instead of granting an admin role.
#
# It is safe to run twice: an existing role is reused and a binding that is already there is left as it
# is. IAM changes can take a couple of minutes to apply.
#
# This changes IAM in the Google project, so it must run as a Google account that may create roles and
# edit the project's IAM policy (for example a project Owner), which is usually not the account Meterist
# itself uses. Use --account to say which one. Use --dry-run to see the gcloud commands without running
# anything. Needs the gcloud CLI (not needed for --dry-run) and jq (only to read --credential-file).
#
# The service account is read from the tenant's Meterist credential file (the JSON you give to
# `credentials set`) or given directly. Only its client_email is read; the key is never printed.
#
# Usage:
#   grant-gemini-roster-permission.sh --project <gcp-project> (--credential-file <file> | --service-account <email>)
#                                     [--account <gcloud-account>] [--role-id <id>] [--remove] [--dry-run]
#
#   --project           The Google Cloud project that owns the Gemini Enterprise app (the credential's
#                       DiscoveryEngineProjectId). Required.
#   --credential-file   The tenant's Gemini credential JSON, to read the service account's email from.
#   --service-account   The service account's email (name@project.iam.gserviceaccount.com).
#   --account           The gcloud account to run as (passed to every gcloud call). Defaults to the active account.
#   --role-id           The custom role's id. Defaults to meteristLicenceRosterReader.
#   --remove            Remove the service account's binding instead of adding it. The role is left in place.
#   --dry-run           Print the gcloud commands and run nothing.
#
# Afterwards, check it with:
#   dotnet run --project src/Meterist.Cli -- roster snapshot --tenant <tenant> --vendor gemini-enterprise --dry-run

set -euo pipefail

PERMISSION="discoveryengine.userStores.listUserLicenses"
PROJECT="" CREDENTIAL_FILE="" SERVICE_ACCOUNT="" ACCOUNT="" ROLE_ID="meteristLicenceRosterReader" REMOVE=0 DRY_RUN=0

die() { echo "$1" >&2; exit 1; }

usage() { sed -n '2,/^set -euo/p' "$0" | sed '$d' | sed 's/^# \{0,1\}//'; }

while [[ $# -gt 0 ]]; do
  case "$1" in
    --project) [[ $# -ge 2 ]] || die "--project needs a value."; PROJECT="$2"; shift 2 ;;
    --credential-file) [[ $# -ge 2 ]] || die "--credential-file needs a value."; CREDENTIAL_FILE="$2"; shift 2 ;;
    --service-account) [[ $# -ge 2 ]] || die "--service-account needs a value."; SERVICE_ACCOUNT="$2"; shift 2 ;;
    --account) [[ $# -ge 2 ]] || die "--account needs a value."; ACCOUNT="$2"; shift 2 ;;
    --role-id) [[ $# -ge 2 ]] || die "--role-id needs a value."; ROLE_ID="$2"; shift 2 ;;
    --remove) REMOVE=1; shift ;;
    --dry-run) DRY_RUN=1; shift ;;
    -h|--help) usage; exit 0 ;;
    *) die "Unknown option '$1'. Use --help." ;;
  esac
done

# These values go into gcloud arguments, so each is checked against what Google allows before it is used.
[[ -n "$PROJECT" ]] || die "--project is required."
[[ "$PROJECT" =~ ^[a-z][a-z0-9-]{4,28}[a-z0-9]$ ]] || die "--project '$PROJECT' is not a Google Cloud project id (6 to 30 lowercase letters, digits and hyphens, starting with a letter)."
[[ "$ROLE_ID" =~ ^[A-Za-z0-9_.]{3,64}$ ]] || die "--role-id '$ROLE_ID' is not a valid role id (3 to 64 letters, digits, underscores and dots)."
if [[ -n "$ACCOUNT" ]]; then
  [[ "$ACCOUNT" =~ ^[^[:space:]@]+@[^[:space:]@]+$ ]] || die "--account '$ACCOUNT' is not an email address."
fi

if [[ -z "$SERVICE_ACCOUNT" ]]; then
  [[ -n "$CREDENTIAL_FILE" ]] || die "Give --service-account, or --credential-file to read it from."
  [[ -f "$CREDENTIAL_FILE" ]] || die "Credential file '$CREDENTIAL_FILE' was not found."
  command -v jq >/dev/null 2>&1 || die "jq is needed to read the credential file. Install it, or give --service-account instead."
  SERVICE_ACCOUNT=$(jq -r '.ServiceAccountJson | fromjson | .client_email' "$CREDENTIAL_FILE" 2>/dev/null) \
    || die "Could not read a service account email from '$CREDENTIAL_FILE'. It should be the Meterist Gemini credential JSON, whose ServiceAccountJson holds the downloaded key file's text."
fi

[[ "$SERVICE_ACCOUNT" =~ ^[A-Za-z0-9._-]+@[A-Za-z0-9.-]+\.gserviceaccount\.com$ ]] \
  || die "'$SERVICE_ACCOUNT' does not look like a service account email (name@project.iam.gserviceaccount.com)."

ROLE="projects/$PROJECT/roles/$ROLE_ID"
MEMBER="serviceAccount:$SERVICE_ACCOUNT"
ACCOUNT_ARGS=()
[[ -n "$ACCOUNT" ]] && ACCOUNT_ARGS=("--account=$ACCOUNT")

# Prints the command as it is about to run (or, for --dry-run, instead of running it).
show() { printf '%s' "$1"; shift; printf ' %q' "$@"; printf '\n'; }

run() {
  if [[ $DRY_RUN -eq 1 ]]; then show "[dry run] gcloud" "$@"; return 0; fi
  show "> gcloud" "$@"
  gcloud "$@" || die "gcloud failed. Check that the account used may create roles and edit IAM in project '$PROJECT'."
}

if [[ $DRY_RUN -eq 0 ]]; then
  command -v gcloud >/dev/null 2>&1 || die "The gcloud CLI was not found on the path. Install it, or run this from Cloud Shell, or use --dry-run to see the commands."
else
  echo "(Dry run: a real run first checks whether the role exists, and skips the create step if it does.)"
  echo
fi

echo "Project: $PROJECT"
echo "Service account: $SERVICE_ACCOUNT"
echo "Role: $ROLE"
echo "Running as: ${ACCOUNT:-the active gcloud account}"
echo

if [[ $REMOVE -eq 1 ]]; then
  run projects remove-iam-policy-binding "$PROJECT" ${ACCOUNT_ARGS[@]+"${ACCOUNT_ARGS[@]}"} "--member=$MEMBER" "--role=$ROLE" --condition=None "--format=value(etag)"
  echo
  echo "Removed the binding. The role '$ROLE_ID' is still in the project; delete it with: gcloud iam roles delete $ROLE_ID --project=$PROJECT"
  exit 0
fi

# Create the role only when it is not already there, so a second run does not fail on "already exists".
EXISTS=0
if [[ $DRY_RUN -eq 0 ]]; then
  show "> gcloud" iam roles describe "$ROLE_ID" "--project=$PROJECT" ${ACCOUNT_ARGS[@]+"${ACCOUNT_ARGS[@]}"} "--format=value(name)"
  if gcloud iam roles describe "$ROLE_ID" "--project=$PROJECT" ${ACCOUNT_ARGS[@]+"${ACCOUNT_ARGS[@]}"} "--format=value(name)" >/dev/null 2>&1; then EXISTS=1; fi
fi

if [[ $EXISTS -eq 1 ]]; then
  echo "The role already exists; reusing it."
else
  run iam roles create "$ROLE_ID" "--project=$PROJECT" ${ACCOUNT_ARGS[@]+"${ACCOUNT_ARGS[@]}"} \
    "--title=Meterist licence roster reader" "--description=List Gemini Enterprise user licences (read-only)" \
    "--permissions=$PERMISSION" --stage=GA
fi

run projects add-iam-policy-binding "$PROJECT" ${ACCOUNT_ARGS[@]+"${ACCOUNT_ARGS[@]}"} "--member=$MEMBER" "--role=$ROLE" --condition=None "--format=value(etag)"

echo
echo "Done. IAM can take a couple of minutes to apply. Then check it with:"
echo "  dotnet run --project src/Meterist.Cli -- roster snapshot --tenant <tenant> --vendor gemini-enterprise --dry-run"
