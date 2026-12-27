# Read-only information and log presentation audit

The compact input TextBox theme centers content and draws a focus border even for read-only single-line values. It is appropriate for form inputs, not large information or log panels. This audit distinguishes static informational output from editable inputs, and retains existing result/document semantics.

| Area | Audited / change |
| --- | --- |
| Task center, current/history | Common read-only selectable panel, top-aligned empty state, two-axis scrolling, full original text, selection reset and existing batched 500-line retention unchanged. |
| User/role management | Independent selected principal identity (name, host, kind), existing connection/database scope, list count/status separate, explicit grant query; stale requests invalidated on selection/connection changes; no automatic query/write. |
| Query history / script preview / script library / table design DDL / template preview | Common selectable panels; no-wrap horizontal scrolling for SQL. |
| Execution plan / schema comparison / query profiler | Common selectable detail panels; wrapped text; profiler's compact, one-line target database remains scalar read-only. |
| Data workbench | AI metadata and response, query builder summary and output, test data, quality, dictionary, profile transfer, external import, masking rules/output all use selectable panels, bounded output heights and the same bindings/consent checks. |
| Operation logs | Diagnose, optimize, import/export, backup, statistics, dependency, fragmentation, schema/data compare, code/document generation and script preview remain virtualized per-line lists with scrolling, selectable rows and explicit copy selected/all. No collection joining until copy. |
| Query result full value dialog | Common static text panel preserves original CRLF/tabs. |
| Conversion SQL preview and conversion log | Retained dedicated read-only AvaloniaEdit controls; they already allocate a complete document area and support selection/scrolling and efficient incremental log updates. Do not replace the optimized document path. |
| Help → About | Structured dedicated window; live assembly version, product description, accurate stack, MIT and copyright notice, repository URL/copy/open, normal size without scroll and smaller size retains scrolling. |
| Data grids, status strips, short labels and form fields | Retain native result grids and status labels, compact scalar value where appropriate, and genuinely editable widgets (including conditionally read-only table schema, row editor, SQL and partition editors). No change to actual editable inputs. |

Regression coverage: actual Avalonia P0 task center in light/dark, burst/long-line layout, selection switching, clipboard and immutability; history, principal identity and stale grants, diagnosis log copy; existing P0/P2 previews and workbench interactions. Real database operations restricted to disposable fixtures; no production service tested.
