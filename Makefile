# ============================================================
#  TermWork - build / release entry point
#  Run `make` (or `make help`) for the target list.
#
#  KEEP THIS FILE PURE ASCII. GNU Make on Windows transcodes
#  non-ASCII text read from the makefile, so UTF-8 comments and
#  strings come out as mojibake in `make help`.
#  Check: LC_ALL=C grep -c '[^ -~	]' Makefile    # must be 0
# ============================================================

# --- Windows shell bootstrap (do not remove) -----------------------------
ifeq ($(OS),Windows_NT)
  sp       := $(subst ,, )
  GIT_ROOT := $(patsubst %/cmd,%,$(firstword $(filter %/cmd,$(subst ;, ,$(subst \,/,$(PATH))))))
  ifeq ($(wildcard $(GIT_ROOT)/usr/bin/sh.exe),)
    GIT_ROOT := $(firstword $(foreach d,C:/Program$(sp)Files/Git C:/Program$(sp)Files$(sp)(x86)/Git,\
                  $(if $(wildcard $(d)/usr/bin/sh.exe),$(d))))
  endif
  ifneq ($(GIT_ROOT),)
    PATH_SEP := $(if $(findstring ;,$(PATH)),;,:)
    SHELL    := $(GIT_ROOT)/usr/bin/sh.exe
    export PATH := $(GIT_ROOT)/usr/bin$(PATH_SEP)$(PATH)
  endif
endif

# ============================================================
#  CONFIG
# ============================================================
APP_ID      := TermWork
CSPROJ      := TermWork/TermWork.csproj
RUNTIME     := win-x64

PUBLISH_DIR := publish/$(RUNTIME)
RELEASE_DIR := publish/release

# Production install replaced by `make upgrade` (Windows only).
# The setup is installed silently to the recorded InstallLocation, or
# %LOCALAPPDATA%\Programs\TermWork when none is recorded.
VER := $(strip $(file <VERSION))

PS ?= $(if $(wildcard C:/Program$(sp)Files/PowerShell/7/pwsh.exe),pwsh,powershell)

CONFIG ?= Release
ARGS   ?=
UPGRADE_ARGS ?=
BUMP_ARGS ?=

# ============================================================
.DEFAULT_GOAL := help

.PHONY: help build run test publish package upgrade bump-version verify release clean webui

help:
	@echo "TermWork - available commands"
	@echo "$(if $(VER),  current version: $(VER),[warn] VERSION file missing)"
	@echo ""
	@echo "  make webui        Build the Vue single-page shell (webui/dist)"
	@echo "  make build        Build webui then the solution ($(CONFIG))"
	@echo "  make run          Build and run the WPF host (Debug)"
	@echo "  make test         Run the xunit suite (TermWork.Tests)"
	@echo "  make publish      Single-file publish -> $(PUBLISH_DIR)/"
	@echo "  make package      Portable zip + NSIS installer -> $(RELEASE_DIR)/"
	@echo "  make upgrade      Bump patch version, package, then silently install the NSIS setup"
	@echo "  make bump-version Bump version only (VERSION + csproj; CHANGELOG written separately)"
	@echo "  make verify       Check VERSION / TermWork.csproj / CHANGELOG agree"
	@echo "  make release      verify, then tag v<VER> and push (starts the CI release)"
	@echo "  make clean        Remove build output"
	@echo ""
	@echo "  setup directory: $(RELEASE_DIR)"
	@echo "  make upgrade UPGRADE_ARGS=-DryRun    show what upgrade would do (version not bumped)"
	@echo "  make upgrade BUMP_ARGS=\"-Part minor\"   choose version bump (default: patch)"
	@echo "  CONFIG overrides the build configuration (default: Release)"

webui:
	@cd webui && { [ -d node_modules ] || npm install --no-audit --no-fund; } && npm run build

build: webui
	@dotnet build TermWork.slnx -c $(CONFIG) --nologo

run: webui
	@dotnet run --project $(CSPROJ) -c Debug

test:
	@dotnet test TermWork.Tests/TermWork.Tests.csproj -c $(CONFIG) --nologo

publish: webui
	@$(PS) -NoProfile -ExecutionPolicy Bypass -File scripts/publish.ps1 $(ARGS)
	@echo "[ok] published -> $(PUBLISH_DIR)"

package: webui
	@$(PS) -NoProfile -ExecutionPolicy Bypass -File scripts/package-release.ps1 -OutputDir $(RELEASE_DIR) $(ARGS)
	@echo "[ok] release -> $(RELEASE_DIR)"

# Bump VERSION / csproj only. CHANGELOG.md is written separately before commit.
bump-version:
	@$(PS) -NoProfile -ExecutionPolicy Bypass -File scripts/bump-version.ps1 $(BUMP_ARGS)

# Bump the patch version (unless UPGRADE_ARGS contains -DryRun), package the
# release (portable zip + NSIS setup), then silently install the setup (/S)
# and start the new version. Rolls back the old exe if the new one fails.
upgrade:
	@$(PS) -NoProfile -ExecutionPolicy Bypass -File scripts/bump-version.ps1 $(BUMP_ARGS) $(if $(findstring DryRun,$(UPGRADE_ARGS)),-DryRun,)
	@$(MAKE) package ARGS="$(ARGS)"
	@$(PS) -NoProfile -ExecutionPolicy Bypass -File scripts/upgrade.ps1 -ReleaseDir "$(RELEASE_DIR)" $(UPGRADE_ARGS)

verify:
	@$(PS) -NoProfile -ExecutionPolicy Bypass -File scripts/verify-version.ps1 $(ARGS)

# Outward-facing and hard to undo: pushes the tag that triggers release.yml.
# Refuses a dirty tree (an uncommitted version bump would tag the wrong
# commit) and refuses to reuse an existing tag.
release: verify
	@git diff --quiet && git diff --cached --quiet || { echo "[error] working tree is dirty - commit the version bump first"; exit 1; }
	@git rev-parse -q --verify "refs/tags/v$(VER)" >/dev/null && { echo "[error] tag v$(VER) already exists"; exit 1; } || true
	@git tag -a "v$(VER)" -m "$(APP_ID) v$(VER)"
	@echo "[ok] tagged v$(VER)"
	@git push origin "v$(VER)"
	@echo "[ok] pushed v$(VER) - GitHub Actions is now building the release"

clean:
	@rm -rf TermWork/bin TermWork/obj TermWork.Core/bin TermWork.Core/obj \
		TermWork.Tests/bin TermWork.Tests/obj bin obj "$(PUBLISH_DIR)" \
		TermWork-*.zip webui/dist
	@echo "[ok] cleaned build output"
