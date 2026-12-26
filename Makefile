.DEFAULT_GOAL := help

DOTNET ?= dotnet
NPM ?= npm
PYTHON ?= python3
SOLUTION := Moko.sln
DESKTOP_PROJECT := apps/desktop/Moko.Desktop.csproj
NATIVE_HOST_PROJECT := apps/native-host/Moko.NativeHost.csproj
EXTENSION_DIR := apps/extension
FIXTURE_PORT ?= 8765

.PHONY: help setup dev run doctor native-host test extension-test verify-extension check fmt fmt-check build release fixture probe clean

help: ## Show available commands
	@printf '%s\n' \
		'make setup       Restore .NET dependencies and build the native host' \
		'make dev         Start the Avalonia desktop app' \
		'make check       Format, build, all tests, and extension checks' \
		'make test        Run .NET and extension tests' \
		'make build       Build the complete solution' \
		'make release     Build an unsigned macOS .app bundle' \
		'make fixture     Serve the local Chrome fixture on port 8765' \
		'make probe       Run dev-time platform probe CLI with ARGS="..."' \
		'make clean       Remove .NET and packaging outputs'

setup: native-host ## Restore dependencies and prepare development
	$(DOTNET) restore $(SOLUTION)

doctor: ## Print required tool versions
	@$(DOTNET) --version
	@$(NPM) --version
	@$(PYTHON) --version

dev run: native-host ## Start the Avalonia desktop app
	MOKO_ROOT=$(CURDIR) $(DOTNET) run --project $(DESKTOP_PROJECT)

native-host: ## Build the Chrome Native Messaging host
	$(DOTNET) build $(NATIVE_HOST_PROJECT) --nologo

test: ## Run all automated tests
	$(DOTNET) test $(SOLUTION) --nologo
	$(NPM) test --prefix $(EXTENSION_DIR)

extension-test: ## Verify extension read-only constraints
	$(NPM) test --prefix $(EXTENSION_DIR)

verify-extension: ## Verify MV3 background imports and packaged script files
	node scripts/verify-extension-package.mjs

check: fmt-check build verify-extension test ## Run the complete verification suite

fmt: ## Format .NET sources
	$(DOTNET) format $(SOLUTION)

fmt-check: ## Check .NET formatting
	$(DOTNET) format $(SOLUTION) --verify-no-changes

build: ## Build all projects
	$(DOTNET) build $(SOLUTION) --nologo

release: ## Package Moko.app with native host and extension
	MOKO_ROOT=$(CURDIR) bash scripts/package-macos.sh

fixture: ## Serve the local browser fixture; set FIXTURE_PORT to override
	@printf '%s\n' "Open http://localhost:$(FIXTURE_PORT)/fixtures/local-editor.html"
	$(PYTHON) -m http.server $(FIXTURE_PORT) --directory $(CURDIR)

probe: ## Run the dev-time platform probe CLI (e.g. make probe ARGS="tabs" or ARGS="replay fixtures/captures")
	$(DOTNET) run --project tools/Moko.Probe/Moko.Probe.csproj -- $(ARGS)

clean: ## Remove generated build outputs only
	$(DOTNET) clean $(SOLUTION)
	rm -rf artifacts
