# Copilot instructions

## UI

- Render read-only content (descriptions, comments, transcripts, overviews) as selectable text. Prefer `SelectableTextBlock` or a text surface with native selection. A click must not select or highlight the whole block or row. Do not make read-only text behave like a button; reserve click and hover affordances for controls that actually do something, such as navigation items and fold headings. Cards may group content, but their text must remain selectable and non-interactive.
