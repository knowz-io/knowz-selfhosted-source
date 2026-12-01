---
name: knowz-vault-amend
description: "Apply targeted server-side edits to existing self-hosted Knowz vault items using amend_knowledge. Use when updating, appending to, fixing, or refining an existing knowledge entry without rewriting its entire body."
---

# Knowz Vault Amend (Self-Hosted)

Use this playbook whenever the user asks for a **targeted delta** on an existing Knowz knowledge item (fix a typo, append a caveat, add a section, remove outdated details) without replacing the full body.

## When to Use Amend vs Update vs Create

- **Targeted delta on an existing item** → `amend_knowledge` (applies synchronously on self-hosted Knowz and returns the updated item).
- **Complete new body, tag replacement, title rename only, or moving vaults** → `update_knowledge`.
- **Target item does not exist** → stop and offer `create_knowledge` (`knowz-vault-capture`); never silently fall through from amend to create.

## Workflow

### 1. Resolve and Verify the Target Item

1. If the user gave a knowledge item ID, call `get_knowledge_item(id)` to confirm it exists and inspect its title and vault.
2. Otherwise, scope to the matching vault (from `knowz-vaults.md` or `list_vaults`) and call `search_knowledge(query: subject, vaultId, limit: 5)`:
   - **One clear match:** proceed.
   - **Multiple plausible matches:** present the top 3 titles + snippets and ask the user to choose.
   - **Zero matches:** report that no existing item matched and offer to create a new entry instead. Stop.

### 2. Confirm the Exact Delta

Never auto-amend. Show the user:
- Target vault and existing title (plus item ID)
- The exact natural-language edit instruction / delta

Proceed only on explicit user confirmation.

### 3. Apply via `amend_knowledge`

Read `references/amend-guide.md` for guidance on writing clear delta instructions and handling failures.

1. Call `amend_knowledge(id: knowledgeId, instruction: deltaInstruction)`.
   - Send **only** the natural-language delta instruction — never re-send the full prior body.
2. If the target item is missing or the call fails, report the error clearly and never fall through to `create_knowledge`. If a local Knowz plugin is installed and the failure was transient, defer offline queueing to that local tooling.
3. On success, report the updated title, vault, and short summary of the applied change.
