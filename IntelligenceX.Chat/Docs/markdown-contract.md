# IntelligenceX Markdown Contract

This document describes the intended markdown pipeline for `IntelligenceX.Chat`.

## Goals

- keep explicit OfficeIMO-owned transcript markdown contracts across render, export, and DOCX flows
- isolate OfficeIMO host/runtime capability checks from transcript normalization
- keep DOCX-only compatibility behavior explicit instead of mixing it into the general transcript path

## Pipeline

### 1. App history normalization

Raw assistant/user message text first enters the App normalization entrypoints in `TranscriptMarkdownPreparation`.

The App-owned part of this stage is for host-level transcript shaping such as:

- malformed strong delimiters
- collapsed list markers
- broken parenthetical spacing

The explicit IX transcript markdown contract now lives in OfficeIMO presets and renderer preprocessors. That OfficeIMO-owned layer covers IX transcript semantics such as:

- legacy tool heading/slug cleanup
- standalone separator cleanup before headings
- legacy IX visual fence upgrades
- post-parse document transforms such as semantic visual code-block upgrades

The App still owns when these entrypoints run during transcript load, preview, render, and export preparation.

The App entrypoint for this stage is `TranscriptMarkdownPreparation`, which now also owns:

- persisted transcript repair during conversation load
- streaming preview normalization for in-progress assistant deltas

`TranscriptMarkdownNormalizer` repairs transcript text through `OfficeIMO.Markdown.MarkdownInputNormalizer.Normalize(...)` with the `MarkdownInputNormalizationPreset.IntelligenceXTranscript` preset. Streaming preview uses the same call with `isPartial: true`, which only applies the repairs that don't make visible text jump.

Around that call the App does three things itself:

- decodes escaped line breaks (`\n`) in prose only, because they are content in Mermaid labels and JSON payloads
- splits `Label:- item` onto two lines without touching lists that already start on their own line
- keeps an inline code span that never closes unchanged

IX now runs against the published OfficeIMO package line directly. Local checkout fallbacks were removed so package-mode validation is the primary contract surface.

OfficeIMO now also exposes a generic post-parse document-transform pipeline. IX should treat that as OfficeIMO implementation detail and consume it only through explicit OfficeIMO presets/contracts instead of composing transcript-specific transforms in App code.

### 2. Shared export and DOCX contract

`TranscriptMarkdownContract` in `IntelligenceX.Chat.ExportArtifacts` is the shared export/DOCX orchestration layer used by multiple consumers.

It owns:

- repairing text with the `IntelligenceXTranscript` preset and writing it with the OfficeIMO Markdown profile
- transcript-export cleanup like cached transport marker removal

This keeps `ExportArtifacts` focused on orchestration while OfficeIMO remains the canonical markdown-shaping contract.

The transcript export contract is now intentionally generic-first across markdown artifacts and DOCX preparation:

- transcript export uses generic semantic visual fences like `chart`, `network`, and `dataview`
- downstream markdown/crawl consumers do not need IX-specific alias fences
- any remaining IX-specific runtime DOM details stay internal to the App shell and are not part of the authored markdown contract

In the shared cross-repo corpus, source-derived fixtures should upgrade into generic semantic fences as part of export and render preparation.

### 3. Renderer/runtime contract

The App now calls OfficeIMO renderer APIs directly at the orchestration seam.

It owns:

- transcript renderer option creation in `TranscriptRendererOptions`, based on `IntelligenceXMarkdownRenderer.CreateTranscript(IntelligenceXTranscriptVariant.DesktopShell)`
- runtime diagnostics for loaded OfficeIMO assemblies via a small non-reflection helper

### 4. DOCX adaptation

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

The OfficeIMO markdown runtime diagnostics are currently surfaced through:

- startup renderer diagnostics in the App host
- transcript forensic export snapshots

## OfficeIMO Package Adoption Rules

Before adopting a new `OfficeIMO.Markdown` / `OfficeIMO.MarkdownRenderer` package line in `IntelligenceX`:

- render, markdown export, and DOCX export should all use the intended explicit OfficeIMO transcript contract with IX only orchestrating host-specific entrypoints
- package-mode validation should pass against the exact package versions chosen for adoption
- any remaining OfficeIMO-specific behavior should be documented and intentional
- host/runtime capability checks should stay isolated from transcript content normalization

The detailed adoption checklist lives in [markdown-package-readiness.md](markdown-package-readiness.md).
