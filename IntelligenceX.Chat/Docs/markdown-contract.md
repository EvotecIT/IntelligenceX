# IntelligenceX Markdown Contract

This document describes the intended markdown pipeline for `IntelligenceX.Chat`.

## Goals

- keep explicit OfficeIMO-owned transcript markdown contracts across markdown export and DOCX flows
- keep DOCX-only compatibility behavior explicit instead of mixing it into the general transcript path

## Pipeline

### 1. Shared export and DOCX contract

`TranscriptMarkdownContract` in `IntelligenceX.Chat.ExportArtifacts` is the shared export/DOCX orchestration layer used by multiple consumers.

It owns:

- repairing text with the `IntelligenceXTranscript` preset and writing it with the OfficeIMO Markdown profile
- transcript-export cleanup like cached transport marker removal

This keeps `ExportArtifacts` focused on orchestration while OfficeIMO remains the canonical markdown-shaping contract.

The transcript export contract is now intentionally generic-first across markdown artifacts and DOCX preparation:

- transcript export uses generic semantic visual fences like `chart`, `network`, and `dataview`
- downstream markdown/crawl consumers do not need IX-specific alias fences
- answers are asked to write charts as `chartforgex` and networks as `mermaid`; both pass through unchanged, and JSON visuals in older chats are still read

In the shared cross-repo corpus, source-derived fixtures should upgrade into generic semantic fences as part of export preparation.

### 2. DOCX adaptation

`OfficeImoArtifactWriter` owns DOCX writer concerns only.

`ExportArtifacts` now delegates directly to explicit OfficeIMO.Word.Markdown contracts for transcript DOCX conversion:

- `MarkdownWordExportOptions.CreateIntelligenceXTranscript(...)`, which also keeps consecutive `Label: value` lines as separate paragraphs

It should be limited to:

- invoking OfficeIMO Word-markdown transcript presets
- image allow-listing and sizing
- runtime/package diagnostics for loaded OfficeIMO Word markdown assemblies
- invoking the shared transcript markdown contract for DOCX preparation

It should not become the main place where transcript markdown semantics are decided.

This branch already removes the temporary OfficeIMO runtime contract wrappers and switches the existing orchestration seams to direct OfficeIMO API calls.

## OfficeIMO Package Adoption Rules

Before adopting a new `OfficeIMO.Markdown` / `OfficeIMO.MarkdownRenderer` package line in `IntelligenceX`:

- markdown export and DOCX export should all use the intended explicit OfficeIMO transcript contract with IX only orchestrating host-specific entrypoints
- package-mode validation should pass against the exact package versions chosen for adoption
- any remaining OfficeIMO-specific behavior should be documented and intentional
- host/runtime capability checks should stay isolated from transcript content normalization

The detailed adoption checklist lives in [markdown-package-readiness.md](markdown-package-readiness.md).
