# CLAUDE.md

Instructions for Claude (and anyone else) working in this repository.

## Branches and pull requests

Every change starts from a ticket: a GitHub issue.

- **Branch name:** `<ticket number>-<ticket title>`, like the PR title, with the title made git-safe: lowercase, every run of characters other than `a-z` and `0-9` replaced by one hyphen, no hyphen at either end. For example `54-add-value-objects`.
- **PR title:** `<ticket number> - <ticket title>`, for example `54 - Add value objects`. Use the issue's title as written.
- **No ticket yet?** Create the issue first, then name the branch and PR from it.
- Link the ticket in the PR body (`Closes #54`).
