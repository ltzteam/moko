# Xiaohongshu adapter

Independent pure state machine for image/text notes. It validates local drafts, recognizes semantic editor elements, pauses for login or verification, fills title/body/tags, uploads ordered local assets one at a time, and marks only the final click as committing.

`fixtures/synthetic-editor.json` is a hand-authored synthetic observation, not a capture from the live service. Selector robustness, upload-completion signals, and real-account publication must be calibrated and manually accepted before this adapter is described as production verified.
