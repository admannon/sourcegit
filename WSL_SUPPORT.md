# WSL Support for SourceGit

This document describes how to use SourceGit with repositories stored in Windows Subsystem for Linux (WSL).

## Overview

SourceGit now supports using Git from WSL, allowing you to:
- Work with repositories stored in the WSL filesystem
- Use the Git executable from your WSL distribution
- Access both Windows and WSL repositories from the same application
- Configure WSL Git globally or per-repository

## Prerequisites

1. Windows 10/11 with WSL2 installed
2. A WSL distribution with Git installed (e.g., Ubuntu, Debian)
3. SourceGit running on Windows

## Setup

### 1. Install Git in WSL

Open your WSL terminal and install Git:

```bash
# For Ubuntu/Debian
sudo apt update
sudo apt install git

# For other distributions, use their respective package managers
```

Verify Git is installed:
```bash
git --version
```

### 2. Enable WSL Support in SourceGit (Global)

1. Open SourceGit
2. Go to **Preferences** (click the gear icon or use `Ctrl+Shift+P`)
3. Navigate to the **GIT** tab
4. Check the box **"Enable WSL Git integration"**
5. (Optional) Specify a WSL distribution name in the **"WSL Distribution"** field
   - Leave empty to use your default WSL distribution
   - Common names: `Ubuntu`, `Ubuntu-22.04`, `Debian`, etc.
6. Click **Save**

**Note:** This sets WSL Git as the default for all repositories. See [Per-Repository Configuration](#per-repository-configuration) for more granular control.

## Usage

### Opening WSL Repositories

#### Method 1: Using Windows Network Path
1. Navigate to `\\wsl$\<distro-name>\` in Windows Explorer
2. Find your repository (e.g., `\\wsl$\Ubuntu\home\username\myrepo`)
3. Drag and drop the folder into SourceGit, or use "Add Repository"

#### Method 2: Using wsl.localhost Path
1. Navigate to `\\wsl.localhost\<distro-name>\` in Windows Explorer
2. Find your repository (e.g., `\\wsl.localhost\Ubuntu\home\username\myrepo`)
3. Drag and drop the folder into SourceGit, or use "Add Repository"

### Path Conversions

SourceGit automatically handles path conversions between Windows and WSL:

- **Windows → WSL**: `C:\Users\username\project` → `/mnt/c/Users/username/project`
- **WSL → Windows**: `/home/username/project` → `\\wsl.localhost\Ubuntu\home\username\project`
- **WSL mnt paths**: `/mnt/c/project` → `C:\project`

### SSH Keys

If you use SSH keys for Git operations:

1. **Windows SSH Keys**: Place your keys in `C:\Users\<username>\.ssh\`
   - SourceGit will automatically convert the path to WSL format
   - Example: `C:\Users\john\.ssh\id_rsa` → `/mnt/c/Users/john/.ssh/id_rsa`

2. **WSL SSH Keys**: You can also use keys stored in WSL
   - Path format: `\\wsl.localhost\Ubuntu\home\username\.ssh\id_rsa`
   - SourceGit will convert this to `/home/username/.ssh/id_rsa` in WSL

## How It Works

SourceGit resolves which `git` executable to use with **location-first precedence**:

1. **Per-repository override** (if set in Repository → Configure → `Git Executable (Override)`)
2. **Location-based WSL detection** (for repositories on `\\wsl.localhost\<distro>\...` or `\\wsl$\<distro>\...`, SourceGit checks whether `git` exists inside that distro and uses it automatically — even if global WSL mode is turned off)
3. **Global / Host Git executable** fallback (from Preferences → GIT)

When running against a WSL repository:

1. Commands execute directly via `wsl.exe -d <distro> --cd <linux-path> --exec <linux-git-path> <args...>` (no shell wrapper string interpolation, preserving spaces, quotes, `$`, `%`, and UTF-8 characters).
2. All direct git streaming commands (`QueryFileContent`, `SaveChangesAsPatch`, `SaveRevisionFile`, `UpdateIndexInfo`) share the same resolution path.
3. Paths going into git (commit/tag temp files, `--pathspec-from-file`, patches, archive outputs, worktrees, local clone/submodule paths, `.issuetracker`) and paths coming back from git (`rev-parse`, `worktree list`) are automatically translated between Windows UNC/drive paths and Linux paths, respecting custom `[automount] root` settings in `/etc/wsl.conf`.
4. **Live file watching**: Windows `FileSystemWatcher` is skipped on WSL UNC paths (preventing the `0xC0000005` crash in #2977). SourceGit uses `inotifywait` inside WSL when installed, falls back to a single persistent Linux-side polling loop otherwise, and also triggers a debounced refresh when the SourceGit window regains focus.
5. **Authentication & credentials**:
   - Probes and forwards a live `SSH_AUTH_SOCK` from the distro's interactive shell / standard socket paths.
   - Forwards `SSH_ASKPASS` via `WSLENV` (`SSH_ASKPASS/p`), `SSH_ASKPASS_REQUIRE=prefer`, `SOURCEGIT_LAUNCH_AS_ASKPASS`, and `SOURCEGIT_WSL_DISTRO` (without overwriting WSLg `DISPLAY`).
   - Preserves the distro's own `credential.helper` when configured, falling back to Windows Git Credential Manager otherwise.
6. **GUI callbacks & external tools**:
   - `--core-editor`, `--rebase-todo-editor`, `--rebase-message-editor`, `--history`, and `--blame` translate Linux paths back to UNC paths using `SOURCEGIT_WSL_DISTRO`.
   - External diff/merge tools wrap `$LOCAL`, `$REMOTE`, `$BASE`, and `$MERGED` with `wslpath -w`.
   - **Open in Terminal** launches `wsl.exe -d <distro> --cd <linux-path>` (in a Windows Terminal tab when `wt.exe` is selected).
   - **Open in VS Code / Insiders / VSCodium / Cursor** uses `--remote wsl+<distro> <linux-path>`.
   - **Open in File Manager** and **Open with Default Editor** normalize WSL UNC paths cleanly without `cmd.exe` UNC warnings.
   - **Scan Repositories** runs a fast POSIX Linux-side `find` scan inside WSL before falling back to standard directory traversal.
   - **Custom Actions** additionally support `${REPO_WSL}` alongside `${REPO}`.

Example command transformation:
```
# What you see:
git status

# What actually runs:
wsl.exe -d Ubuntu --cd /home/username/repo --exec /usr/bin/git --no-pager -c core.quotepath=off ... status
```

## Troubleshooting

### Git Version Shows as Invalid

**Problem**: SourceGit shows a warning that Git is invalid.

**Solution**: 
- Ensure Git is installed in WSL: `wsl git --version`
- Check that the correct distribution is specified in preferences
- Try unchecking and re-checking "Enable WSL Git integration"

### Repository Operations Fail

**Problem**: Git operations fail with path errors.

**Solution**:
- Verify the repository path is accessible from WSL
- Try opening WSL terminal and running `cd <path>` to test accessibility
- Ensure file permissions are correct in WSL

### Performance Issues

**Problem**: Operations are slower than expected.

**Solution**:
- Store repositories in WSL filesystem (`/home/...`) rather than Windows filesystem (`/mnt/c/...`)
- Install `inotify-tools` in WSL (`sudo apt install inotify-tools`) for instant file watching instead of the 2-second polling fallback

### SSH Keys Not Working

**Problem**: SSH authentication fails.

**Solution**:
- Verify SSH key permissions: `chmod 600 ~/.ssh/id_rsa` in WSL
- Test SSH connection: `wsl ssh -T git@github.com`
- Check that the key path is correctly specified in SourceGit

## Best Practices

1. **Repository Location**:
   - For best performance, store repositories in WSL filesystem: `/home/username/projects/`
   - Access them via: `\\wsl.localhost\Ubuntu\home\username\projects\`

2. **Install `inotify-tools`**:
   - Enables instant, event-driven repository refresh inside WSL.

3. **Git Configuration**:
   - Configure Git in WSL separately from Windows Git
   - Set user name and email in WSL: 
     ```bash
     git config --global user.name "Your Name"
     git config --global user.email "your.email@example.com"
     ```

4. **Line Endings**:
   - Set `core.autocrlf=input` in WSL to avoid line ending issues
   - SourceGit respects the Git configuration in WSL

## Per-Repository Configuration

You can override the auto-detected or global Git executable on a per-repository basis:

1. Open the repository in SourceGit
2. Click **⚙️ Configure** (or Repository → Configure)
3. In the **GIT** tab, find **"Git Executable (Override)"**
4. Enter a path or WSL git spec in format: `wsl:Ubuntu:/usr/bin/git`
5. Click **OK**

**See [PER_REPOSITORY_GIT.md](PER_REPOSITORY_GIT.md) for complete documentation on per-repository configuration.**

## Notes

- End-to-end execution of `wsl.exe`, WSLg/askpass dialogs, GCM prompts, and `wt.exe` requires Windows with WSL2 installed and configured.
- Unit tests for path conversion, automount root parsing, argument splitting, `WSLENV` merging, distro parsing, error decoding, repo scanning scripts, and override lookup live in `tests/SourceGit.Tests`.

---

**Note**: This feature requires Windows 10 version 1903 or later with WSL2 installed and configured.
