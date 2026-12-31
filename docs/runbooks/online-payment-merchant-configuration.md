# Online payment merchant configuration

## Offline manifest contract

`MerchantConfigurationMaterializer` is a pure validation/materialization seam
for a caller supplied manifest, authoritative Property ID set, operation
requirements, and injected `IMerchantSecretResolver`. Its test fixtures use
synthetic keys and do not read application configuration or contact a
provider. The resolver is an interface only: this work does not choose or
implement a secret store.

Each declaration names one Property ID, the offline provider identifier
`vnpay` exercised by [PaymentAttemptVnpayAdapterHttpTests.cs](../../Back_End/tests/TheBha.IntegrationTests/PaymentAttemptVnpayAdapterHttpTests.cs), one exact eight-character merchant code, one or more existing VNPAY purposes, and an opaque secret reference. This fixture identifier is not a claim about production configuration. The supported purposes are:

- `IssuePay` — sign a new PAY link;
- `AuthenticateIpn` — offer a key as a candidate for callback authentication;
- `SignQueryDr` — sign a QueryDR request and check its answer.

The caller supplies the known Property IDs and the exact requested operation
bindings. The known set proves that a Property exists; it does not require
every Property to have a merchant. A requirement selects only the declaration
with the same Property, provider, merchant code, and purpose. Matching is
ordinal and has no trim, alias, default, or cross-Property fallback. Multiple
purposes may be declared on one entry. Two declarations for the same
Property/provider/merchant are refused rather than combined, even if their
purposes or references differ.

All structural declarations and requirements are checked before resolution.
Only entries needed for the supplied requirements are resolved, once per
entry per materialization. An unavailable value, invalid key, or resolver
exception refuses the whole materialization. Failure results expose no
selector set, and diagnostic text does not include manifest values, opaque
references, resolved values, or exception text. No resolved value is cached
across materializations.

The resulting selectors reuse `VnpayMerchantConfigSelector` and its exact
purpose behavior. A Property scope does not infer which merchant should issue
a payment or establish channel eligibility. On rotation, an explicit manifest
can name the new issuing merchant while retaining the former merchant for
IPN and QueryDR operations. This fixture contract does not establish that
charge verification or the Known-with-NoAttempt path now implements a stored
merchant binding.

Each current consumer receives one selector. Future wiring must determine the
Property and provider before choosing the selector for that scope. Keep
selectors separate: different Properties can use the same merchant code, so
flattening them into a global code lookup would lose the Property boundary.

## Separate runtime proof required

Offline fixture validation proves only the manifest-to-resolver-to-selector
contract with synthetic data. Before any real startup use, the following
decisions and evidence remain open:

- the application configuration source and behavior when configuration is
  invalid, including the OFF-mode behavior;
- the enrollment and authoritative Property eligibility policy;
- the production secret-provider implementation, access controls, rotation
  process, and evidence that references resolve to the intended merchant
  material;
- startup validation and runtime activation behavior;
- integration evidence for persisted merchant bindings, callback
  authentication, charge verification, and QueryDR behavior after rotation.

This runbook does not authorize real credentials, startup wiring, dependency
injection changes, deployment, UAT, or provider access. Keep online-payment
activation off until those separate runtime decisions and proofs are made.
