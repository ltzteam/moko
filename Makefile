.DEFAULT_GOAL := help

CARGO ?= cargo
NPM ?= npm
PYTHON ?= python3
DESKTOP_DIR := apps/desktop
EXTENSION_DIR := apps/extension
NPM_STAMP := $(DESKTOP_DIR)/node_modules/.moko-npm.stamp
NATIVE_HOST_BINARY := $(CURDIR)/target/debug/moko-native-host
NATIVE_HOST_MANIFEST_DIR := $(HOME)/Library/Application Support/Google/Chrome/NativeMessagingHosts
NATIVE_HOST_MANIFEST := $(NATIVE_HOST_MANIFEST_DIR)/com.moko.native_host.json
FIXTURE_PORT ?= 8765
EXTENSION_ID ?= jijmbokeffcbnccpkmgffonfhjajgaaj

.PHONY: help setup install doctor dev run native-host install-native-host \
	frontend-build typecheck test extension-test check fmt fmt-check clippy \
	build release fixture clean

help: ## Show available commands
	@printf '%s\n' \
		'make setup                 Install JS dependencies and fetch/build native components' \
		'make dev                   Build the native host and start the Tauri app' \
		'make check                 Run all formatting, lint, tests, and frontend build checks' \
		'make test                  Run Rust, desktop type, and extension tests' \
		'make build                 Build the complete debug workspace' \
		'make release               Build the complete release workspace' \
		'make fixture               Serve the local browser fixture on port 8765' \
		'make native-host           Build the Chrome Native Messaging host' \
		'make install-native-host  Install the development Chrome manifest with the stable ID' \
		'make fmt                   Format Rust code' \
		'make clean                 Remove Rust and frontend build outputs'

setup install: $(NPM_STAMP) native-host ## Install dependencies and prepare development
	$(CARGO) fetch

$(NPM_STAMP): $(DESKTOP_DIR)/package.json $(DESKTOP_DIR)/package-lock.json
	$(NPM) ci --prefix $(DESKTOP_DIR)
	@touch $@

doctor: ## Print required tool versions
	@node --version
	@$(NPM) --version
	@rustc --version
	@$(CARGO) --version
	@$(PYTHON) --version

dev run: $(NPM_STAMP) native-host ## Start the desktop app in development mode
	$(NPM) run tauri --prefix $(DESKTOP_DIR) -- dev

native-host: ## Build the Native Messaging host
	$(CARGO) build -p moko-native-host

install-native-host: native-host ## Install a user-scoped Chrome manifest with the stable extension ID
	@test -n "$(EXTENSION_ID)" || { printf '%s\n' 'Usage: make install-native-host EXTENSION_ID=<unpacked-extension-id>'; exit 1; }
	@mkdir -p "$(NATIVE_HOST_MANIFEST_DIR)"
	@MOKO_MANIFEST_SRC="$(CURDIR)/apps/native-host/com.moko.native_host.json" \
		MOKO_MANIFEST_DEST="$(NATIVE_HOST_MANIFEST)" \
		MOKO_HOST_BINARY="$(NATIVE_HOST_BINARY)" \
		MOKO_EXTENSION_ID="$(EXTENSION_ID)" \
		$(PYTHON) -c 'import json, os; src=json.load(open(os.environ["MOKO_MANIFEST_SRC"])); src["path"]=os.environ["MOKO_HOST_BINARY"]; src["allowed_origins"]=["chrome-extension://"+os.environ["MOKO_EXTENSION_ID"]+"/"]; json.dump(src, open(os.environ["MOKO_MANIFEST_DEST"], "w"), indent=2)'
	@printf '%s\n' "Installed $(NATIVE_HOST_MANIFEST)"

frontend-build: $(NPM_STAMP) ## Typecheck and build the desktop frontend
	$(NPM) run build --prefix $(DESKTOP_DIR)

typecheck: $(NPM_STAMP) ## Typecheck the desktop frontend
	$(NPM) run typecheck --prefix $(DESKTOP_DIR)

test: $(NPM_STAMP) ## Run all automated tests
	$(CARGO) test --workspace
	$(NPM) run typecheck --prefix $(DESKTOP_DIR)
	$(NPM) test --prefix $(EXTENSION_DIR)

extension-test: ## Verify extension read-only constraints
	$(NPM) test --prefix $(EXTENSION_DIR)

check: fmt-check clippy test frontend-build ## Run the complete verification suite

fmt: ## Format Rust code
	$(CARGO) fmt --all

fmt-check: ## Check Rust formatting
	$(CARGO) fmt --all --check

clippy: ## Lint all Rust targets
	$(CARGO) clippy --workspace --all-targets -- -D warnings

build: frontend-build ## Build all debug binaries
	$(CARGO) build --workspace

release: frontend-build ## Build all release binaries
	$(CARGO) build --release --workspace

fixture: ## Serve the local fixture; set FIXTURE_PORT to override
	@printf '%s\n' "Open http://localhost:$(FIXTURE_PORT)/fixtures/local-editor.html"
	$(PYTHON) -m http.server $(FIXTURE_PORT) --directory $(CURDIR)

clean: ## Remove generated build outputs only
	$(CARGO) clean
	rm -rf $(DESKTOP_DIR)/dist
