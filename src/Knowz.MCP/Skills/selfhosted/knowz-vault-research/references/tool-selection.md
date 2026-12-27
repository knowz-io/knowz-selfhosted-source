# Knowz MCP Read Tool Selection (Self-Hosted)

Choose the narrowest tool that answers the user's question without flooding context.

| Goal | Preferred MCP Tool(s) | Notes |
|---|---|---|
| Discover vaults and IDs | `list_vaults(includeStats: true)` | Only for browsing or unresolved IDs. Skip for general discovery. |
| Semantic/hybrid search | `search_knowledge` | Omit `vaultId` for authorized unbound discovery. For one vault set `vaultId` and `includeChildVaults: false`. Use `tags` + `requireAllTags` for tag filtering. |
| Synthesized Q&A | `ask_question` | Use `researchMode: true` for architectural, comparative, or multi-part questions; pass `conversationId` for follow-ups. |
| Evidence-backed agentic search | `advanced_search`, `list_matching_items` | Use when deterministic source summaries or collection matching are needed. |
| Topics & vault browsing | `list_topics`, `get_topic_details`, `list_vault_contents`, `list_knowledge_items` | Paginate `list_knowledge_items` rather than assuming all items fit in one page. |
| Aggregate stats & counts | `get_statistics`, `count_knowledge` | Overview counts across vaults and knowledge types. |
| Full item content | `get_knowledge_item`, `bulk_get_knowledge_items` | Open promising hits before summarizing thin snippets. |
| Entities, versions & discussion | `find_entities`, `get_version_history`, `list_comments` | Useful for attribution, change audit trails, and threaded discussions. |
| File/title pattern lookup | `search_by_file_pattern`, `search_by_title_pattern` | Supports `*` and `?` wildcards. |
