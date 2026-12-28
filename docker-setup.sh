#!/bin/sh

# Color codes
BLUE="\033[1;34m"
GREEN="\033[1;32m"
RESET="\033[0m"

status() {
    printf "${BLUE}→ %s...${RESET}\n" "$1"
}

done_status() {
    printf "${GREEN}✓ %s done${RESET}\n" "$1"
}

# Create directories
status "Creating directories"
mkdir -p environments log exports data && done_status "Directories"

# Download files
status "Downloading appsettings.json"
curl -fSL https://raw.githubusercontent.com/melosso/trignis/refs/heads/main/Source/appsettings.json -o appsettings.json && done_status "appsettings.json"

status "Downloading environments/example.yaml"
curl -fSL https://raw.githubusercontent.com/melosso/trignis/refs/heads/main/Source/environments/example.yaml -o environments/example.yaml && done_status "environments/example.yaml"

status "Downloading docker-compose.yml"
curl -fSL https://raw.githubusercontent.com/melosso/trignis/refs/heads/main/docker-compose.yml -o docker-compose.yml && done_status "docker-compose.yml"

# Existing keys are kept
status "Creating keys in .env"
( umask 077; touch .env )
for name in TRIGNIS_ENCRYPTION_KEY TRIGNIS_ADMIN_API_KEY; do
    grep -q "^$name=." .env || printf '\n%s=%s\n' "$name" "$(od -An -N32 -tx1 /dev/urandom | tr -d ' \n')" >> .env
done && done_status ".env"

# Prompt at the end
printf "Sign in with the TRIGNIS_ADMIN_API_KEY value from .env. Back up .env and the data folder.\n"
printf "${GREEN}Setup complete. You can now run 'docker compose up -d' if needed.${RESET}\n"
