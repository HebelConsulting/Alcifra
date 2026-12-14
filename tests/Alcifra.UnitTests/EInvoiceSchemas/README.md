# E-invoice schemas — provenance, and why they live HERE

The official XML schemas two public e-invoice dialects are published under, vendored so the test suite can
prove that the fixtures `EInvoiceSchemaValidationTests` feeds to `EInvoiceExtractor` are **conforming
documents**, not shapes that merely resemble one (ADR 1168):

- **CII D16B** (`cii/`, four files): the UN/CEFACT CrossIndustryInvoice schema, as published in the EU's
  EN 16931 validation artefacts repository — `ConnectingEurope/eInvoicing-EN16931`, branch `master`,
  `cii/schema/D16B SCRDM (Subset)/uncoupled clm/CII/uncefact/data/standard/`. Copyright (C) UN/CEFACT (2016),
  whose header (in each file) permits copying and distribution with the notice included, and prohibits
  modifying the files themselves — which is why they are vendored byte-for-byte.
- **UBL 2.1** (`ubl/maindoc/UBL-Invoice-2.1.xsd` + `ubl/common/`): the OASIS Universal Business Language
  2.1 package — `https://docs.oasis-open.org/ubl/os-UBL-2.1/UBL-2.1.zip`, the `xsd/` tree, keeping its
  `maindoc/` + `common/` layout because the schema's own `schemaLocation="../common/…"` imports depend on it.
  Copyright (c) OASIS Open 2013, notices included in each file.

Downloaded 2026-12-14. **These files are TEST-ONLY**: they are never loaded by the product. The runtime
reader stays the tolerant, local-name-based one (ADR 1168) — the schemas exist here to keep its fixtures
honest, and they are copied to the test output (`Content`, see the csproj) so the suite runs hermetically.

When a module later EMITS e-invoices, the typed classes generated from these same schemas are the right
shape for the OUTPUT side (ADR 1114) — this folder is the source those generated classes would come from.
