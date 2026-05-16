# Project Mandates: Super Simple Receipts

This file contains foundational rules that all AI agents MUST follow when operating in this workspace. These rules take precedence over general defaults.

## Data Safety & Persistence
- **NEVER Reset the Database:** Do not delete, reset, or overwrite `kashflow_learning.db` unless explicitly instructed by the user. 
- **Mandatory Backups:** ALWAYS create a timestamped backup copy (e.g., `kashflow_learning.db.bak`) before making any changes that might affect the database schema, data integrity, or persistence logic.
- **Preserve User Learning:** The `SupplierAliases` and `SupplierDefaults` tables contain user-defined mappings. Any refactoring must ensure these mappings remain intact and accessible.

## Engineering Standards
- **LAN Access:** Ensure that both the Frontend (Vite) and Backend (ASP.NET Core) remain configured for LAN access (binding to `0.0.0.0` or `--host`).
- **Dynamic Matching:** The frontend `useEffect` logic for dynamic supplier matching is a core feature. Do not "simplify" it in a way that removes the ability to apply the latest learned mappings to items in the inbox.
- **Google Drive Hierarchy:** Maintain the `SS Receipts/[Year]/[Month]` folder structure and the `[SupplierCode]-yyyy-mm-dd-[Reference]` filename convention.
