# Self-Hosted Amend Reference

## Synchronous Execution

On the self-hosted edition of Knowz, `amend_knowledge` applies the natural-language edit instruction synchronously and returns the updated item directly:

```json
{
  "id": "<knowledge-item-guid>",
  "instruction": "<concise natural-language delta>"
}
```

## Writing Reliable Delta Instructions

- Name the exact section, fact, or caveat being added, fixed, or removed.
- Avoid sending a full rewritten body — use `update_knowledge` when replacing the entire content.
- Keep each amend focused on one logical change so version history (`get_version_history`) stays readable.
- If the target item was deleted or changed unexpectedly, re-read with `get_knowledge_item(id)` and confirm with the user before retrying.
