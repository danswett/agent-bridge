# Agent-envelope verification snapshots

The AP4 library used by [same-account messaging](https://github.com/danswett/agent-bridge/issues/728)
keeps a parsed envelope's claims and signed bytes together. `Envelope.Parse`
owns its decoded body and signature buffers; public byte-array access returns
copies. Parsed heads, chain senders and known provenance origins use immutable
storage that exposes no mutable backing collection through `ICollection.SyncRoot`,
including after verification. A successful `Verify` cannot authenticate bytes
different from the claims that the caller inspected.

`VerifiedEnvelope.BodyBytes` also copies on construction, initialization and
access. Editing an exported array or retaining an initializer's array cannot
change that snapshot or another verification of the parsed envelope. A `with`
expression still creates a caller-authored record, not new signature evidence.
These ownership guarantees do not change the canonical wire encoding, signature
framing, lite checks or callers' existing authority and replay responsibilities.
