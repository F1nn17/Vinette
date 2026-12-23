# Single entry point for building, testing and running Vinette.
# Requires GNU Make, .NET SDK (see backend/global.json), Node.js LTS with corepack.

SHELL := /usr/bin/env bash
.SHELLFLAGS := -eu -o pipefail -c

BACKEND  := backend
FRONTEND := frontend
SLN      := Vinette.sln
API      := src/Vinette.Api/Vinette.Api.csproj
IMAGE    ?= vinette:dev
VERSION  ?= $(shell sed -n 's:.*<VersionPrefix>\(.*\)</VersionPrefix>.*:\1:p' $(BACKEND)/Directory.Build.props)

# Python 3 is needed only for `make seed`.
PYTHON ?= $(shell command -v python3 2>/dev/null || command -v python 2>/dev/null)
SEED_ARGS ?=
LOAD_ARGS ?=
# Extra arguments for the test host of `make test-integration` (CI passes the TRX report here).
TEST_ARGS ?=

# pnpm is pinned by "packageManager" in frontend/package.json and resolved through corepack.
export COREPACK_ENABLE_DOWNLOAD_PROMPT := 0
DOTNET := cd $(BACKEND) && dotnet
PNPM := cd $(FRONTEND) && corepack pnpm

.DEFAULT_GOAL := help
.PHONY: help setup dev dev-backend dev-frontend dev-mail dev-mail-check dev-mail-down seed seed-reset load-test fuzz build test coverage test-integration e2e e2e-browsers lint check-version release-check check-bundle check-licenses check-pins check-file-size check-quarantine check-observability check-docs check-alerts dr-drill redis-sentinel-test policy-test check-openapi helm-ha-check upgrade-test third-party-licenses format check api-types docker scan-image package clean

help: ## Show available targets
	@grep -E '^[a-z-]+:.*## ' $(MAKEFILE_LIST) | awk -F':.*## ' '{printf "  %-14s %s\n", $$1, $$2}'

setup: ## Restore backend and install frontend dependencies
	$(DOTNET) restore $(SLN)
	$(PNPM) install --frozen-lockfile

dev: ## Run backend and frontend dev servers in parallel
	$(MAKE) -j2 dev-backend dev-frontend

dev-backend:
	$(DOTNET) watch run --project src/Vinette.Api --launch-profile Vinette.Api

dev-frontend:
	$(PNPM) dev

dev-mail: ## Start the Dovecot dev mail server (alice@vinette.test / alice-pass)
	docker compose -f deploy/docker/compose.dovecot.yaml up -d --wait

dev-mail-check: ## Verify the IMAP capabilities Vinette needs on the dev mail server
	bash deploy/docker/dev-mail/check-capabilities.sh

dev-mail-down: ## Stop the dev mail server and discard its data
	docker compose -f deploy/docker/compose.dovecot.yaml down -v

seed: ## Load the test emails (backend/tests/fixtures) into alice's and bob's dev mailboxes; idempotent
	$(PYTHON) deploy/docker/dev-mail/seed.py $(SEED_ARGS)

seed-reset: ## Delete previously seeded emails and load them again
	$(PYTHON) deploy/docker/dev-mail/seed.py --reset $(SEED_ARGS)

build: ## Build backend (Release) and frontend
	$(DOTNET) build $(SLN) -c Release --no-restore
	$(PNPM) build

test: ## Run backend and frontend unit tests (no Docker needed)
	$(DOTNET) test --solution $(SLN) --no-restore -- --filter-not-trait "Category=Integration" --filter-not-trait "Category=Long"
	$(PNPM) test
	node --test "scripts/*.test.mjs"

# What `check` runs, with coverage and reports (VIN-280): the TRX and JUnit files, the summary of executed / skipped / retried tests (fails when a suite ran
# nothing or fewer tests than its floor, scripts/test-baseline.json) and the coverage ratchet (fails below scripts/coverage-baseline.json). CI runs it as
# its own job; the numbers only go up: `node scripts/coverage-ratchet.mjs --update` and `node scripts/test-report.mjs ... --update` write new floors.
coverage: ## Unit tests with coverage and reports; fails below the coverage floor (scripts/coverage-baseline.json)
	rm -rf $(BACKEND)/TestResults $(FRONTEND)/coverage $(FRONTEND)/test-results/junit.xml
	$(DOTNET) test --solution $(SLN) --no-restore -- --filter-not-trait "Category=Integration" --coverlet --coverlet-output-format cobertura --report-trx
	$(PNPM) test:coverage
	node scripts/test-report.mjs --trx $(BACKEND)/TestResults --junit $(FRONTEND)/test-results/junit.xml
	node scripts/coverage-ratchet.mjs --backend $(BACKEND)/TestResults --frontend $(FRONTEND)/coverage

# Only the projects that have integration tests, and no ignoring of "no test ran" (exit code 8): if every integration test disappeared (a renamed
# trait, a broken filter), the job must fail instead of passing with nothing run.
test-integration: ## Run backend integration tests against a real Dovecot in Docker (Testcontainers)
	@# The two projects run side by side, each with its own Dovecot (one after the other they take more than half an hour). Each one fails when no
	@# test ran (exit code 8), so an empty filter cannot pass; the exit code of the whole target is "any failed".
	@# Built once first: two builds side by side race on the files of the projects they share (Vinette.Mail), and one of them fails.
	$(DOTNET) build $(SLN) --no-restore
	@status=0; \
	$(DOTNET) test --project tests/Vinette.Mail.Tests --no-build -- --filter-trait "Category=Integration" $(TEST_ARGS) & mail=$$!; \
	$(DOTNET) test --project tests/Vinette.Api.Tests --no-build -- --filter-trait "Category=Integration" $(TEST_ARGS) & api=$$!; \
	wait $$mail || status=1; wait $$api || status=1; exit $$status

# Coverage-guided fuzzing (VIN-339): runs nightly in CI (fuzz.yml), not part of make check.
fuzz: ## Coverage-guided fuzzing of the mail parser and the sanitizer (Linux x86-64; FUZZ_SECONDS per target)
	sh scripts/fuzz.sh

# The long fuzz and chaos tests (VIN-283, VIN-284): tens of thousands of rounds, minutes of work. Not part of make check; nightly in CI (long-tests.yml).
# Projects without a long test are left out, as "no test ran" (exit code 8) is an error.
test-long: ## Run the long fuzz tests (Category=Long; minutes, no Docker)
	$(DOTNET) test --project tests/Vinette.Core.Tests -c Release --no-restore -- --filter-trait "Category=Long"

load-test: ## Load test of a running Vinette (LOAD_ARGS="--users 50 --duration 120"; see docs/performance.md)
	$(DOTNET) run --project tests/Vinette.LoadTest -c Release -- $(LOAD_ARGS)

backup-test: ## Backup, wipe, restore of a Vinette container against the dev mail (make dev-mail and make docker first; docs/backup-restore.md)
	bash scripts/backup-restore-test.sh

e2e: ## Run Playwright e2e tests against the running app (starts backend + frontend; E2E_MAIL=0 skips the dev mail server)
ifneq ($(E2E_MAIL),0)
	$(MAKE) dev-mail
	$(MAKE) seed
endif
	$(PNPM) e2e

e2e-browsers: ## The key e2e scenarios in Firefox and WebKit (VIN-304; install them once: pnpm exec playwright install firefox webkit; E2E_MAIL=0 skips the dev mail server)
ifneq ($(E2E_MAIL),0)
	$(MAKE) dev-mail
	$(MAKE) seed
endif
	cd $(FRONTEND) && VINETTE_E2E_BROWSERS=all corepack pnpm e2e:browsers

lint: check-version check-licenses check-pins check-quarantine check-observability check-docs check-file-size ## Check code style, static analysis, versions and dependency licenses
	$(DOTNET) format $(SLN) --verify-no-changes --no-restore
	$(PNPM) lint

check-bundle: ## The built front end is within its size budget (run after build; budgets: docs/performance.md)
	node scripts/check-bundle-size.mjs

check-file-size: ## Name the source files over 800 lines (a warning in the pull request, never a failure)
	node scripts/check-file-size.mjs

check-pins: ## Actions, base images and dev images are pinned (commit SHA, digest, exact tag)
	node scripts/check-pins.mjs

check-observability: ## The alert rules and the dashboard agree with the chart's copies and with docs/observability.md
	node scripts/check-observability.mjs

check-alerts: ## Unit tests of the alert rules as the chart renders them (helm and docker; docs/observability.md)
	sh scripts/check-alerts.sh

dr-drill: ## Drill of disaster recovery: lose everything, restore from a backup, check, measure (docker and the image vinette:dev; docs/disaster-recovery.md)
	bash scripts/dr-drill.sh

redis-sentinel-test: ## Loss of the Redis master behind Sentinel, with the image vinette:dev (docker; docs/disaster-recovery.md)
	bash scripts/redis-sentinel-test.sh

policy-test: ## Try the image signature policies of deploy/policy in the cluster of the current kubectl context (a disposable one: kind)
	bash scripts/policy-test.sh

check-docs: ## ROADMAP counters, links between the documents and the make targets named in them agree with the repository
	node scripts/check-docs.mjs

check-quarantine: ## No unstable e2e scenario is in quarantine without an owner, or past its expiry date
	node scripts/check-quarantine.mjs

release-check: ## What a machine can check before a release tag (milestones closed, one version, changelog), and what the owner ticks; changes nothing (docs/releasing.md)
	node scripts/release-checklist.mjs

check-version: ## Backend, frontend and Helm chart versions must match (Directory.Build.props is the source)
	node scripts/check-version.mjs

third-party-licenses: ## Rewrite THIRD-PARTY-LICENSES.md (what ships with Vinette and under which license)
	node scripts/check-licenses.mjs --write

check-licenses: ## NuGet and npm dependency licenses must be compatible with Apache-2.0 (run make setup first)
	node scripts/check-licenses.mjs

format: ## Auto-format backend and frontend
	$(DOTNET) format $(SLN) --no-restore
	$(PNPM) format

check: lint test build check-bundle ## Everything CI runs: lint, test, build, bundle size

api-types: ## Regenerate TypeScript API types from the backend OpenAPI document
	$(DOTNET) build $(API) --no-restore --no-incremental -p:GenerateOpenApi=true
	$(PNPM) api-types

check-openapi: api-types ## The checked-in OpenAPI document and TypeScript types are what the code makes (fails with a diff if not: run `make api-types` and commit)
	git diff --exit-code -- backend/openapi frontend/src/shared/api/schema.d.ts

docker: ## Build the container image (IMAGE=vinette:dev)
	docker build -f deploy/docker/Dockerfile --build-arg VERSION=$(VERSION) -t $(IMAGE) .

scan-image: ## Scan the container image for vulnerabilities (IMAGE=vinette:dev); SBOM=file.json also writes its SBOM
	sh scripts/scan-image.sh $(IMAGE) $(SBOM)

helm-ha-check: ## Try the high-availability profile of the Helm chart in the cluster of the current kubectl context (image vinette:dev loaded into it; docs/helm.md)
	bash scripts/helm-ha-check.sh

upgrade-test: ## Upgrade from the previous release in the cluster of the current kubectl context (a disposable one: kind; image vinette:dev loaded into it; docs/upgrade.md)
	bash scripts/upgrade-test.sh

package: ## Archive for a bare-metal install: artifacts/vinette-VERSION.tar.gz (the application with the front end, the unit file, the sample config)
	$(PNPM) build
	rm -rf artifacts/vinette-$(VERSION) artifacts/vinette-$(VERSION).tar.gz
	mkdir -p artifacts/vinette-$(VERSION)/app
	$(DOTNET) publish $(API) -c Release --no-self-contained -p:UseAppHost=false -o ../artifacts/vinette-$(VERSION)/app
	cp -r $(FRONTEND)/dist artifacts/vinette-$(VERSION)/app/wwwroot
	rm -f artifacts/vinette-$(VERSION)/app/appsettings.Development.json artifacts/vinette-$(VERSION)/app/web.config
	cp deploy/systemd/vinette.service deploy/config/appsettings.example.json LICENSE NOTICE THIRD-PARTY-LICENSES.md artifacts/vinette-$(VERSION)/
	cp -r licenses artifacts/vinette-$(VERSION)/licenses
	cp docs/install-bare-metal.md artifacts/vinette-$(VERSION)/INSTALL.md
	tar -czf artifacts/vinette-$(VERSION).tar.gz -C artifacts vinette-$(VERSION)
	cd artifacts && sha256sum vinette-$(VERSION).tar.gz > vinette-$(VERSION).tar.gz.sha256
	@echo "artifacts/vinette-$(VERSION).tar.gz"

clean: ## Remove build outputs
	$(DOTNET) clean $(SLN) -v q || true
	find $(BACKEND) -type d \( -name bin -o -name obj \) -prune -exec rm -rf {} +
	rm -rf artifacts $(FRONTEND)/dist $(FRONTEND)/coverage $(FRONTEND)/test-results $(FRONTEND)/playwright-report
