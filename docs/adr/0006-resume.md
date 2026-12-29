# ADR-0006: Resume

**Status:** Accepted for v1 development

The documents disagree: resume is a product principle, P1 in the requirements (FR-020), "can follow v1" in the protocol, but part of Phase 3 and the release checklist. The requirements document sets priorities, so **v1 ships without resume** unless the product owner raises FR-020 to P0.

Consequences:

- An interrupted transfer fails with a clear reason and is sent again. Files that were already verified stay in place.
- `Paused` exists in the state model (FR-042) but nothing reaches it yet. `pause` and `resume_request` are reserved.
- Chunks are sequential and individually acknowledged, so a later version can add a durable high-water mark without changing the data frames.
