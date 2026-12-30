# Local Mailer security evidence

MLR-0174 checks V3 acceptance 08.03 using the independently reviewed MLR-0173 commit 3f3a3bba0b0e2da9b511cca39b419d055e3ed35d and current source 651ac4443bf581e2560bddb3222b76c188febb51. This assessment covers the listed application controls in the local ASP.NET test host, with synthetic identities, fake transport and the existing loopback PostgreSQL 16 fixture. The scope decision is in [local-portal-security-20261230.json](../../governance/decisions/local-portal-security-20261230.json).

| Control | Verified behavior | Existing implementation or correction |
| --- | --- | --- |
| Tenant isolation and data exposure | A foreign usage request and a revoked key stop before the usage reader. Own-scope responses and credential diagnostics omit the secret and digest. Usage remains scoped across local API and PostgreSQL tests, including internal and external accounts. | Credential scope is derived by the server in 372b69a. The regression and response checks were added in 3f3a3bb. |
| Developer key lifecycle | Issue and rotation use the server grant. The secret is revealed once. Revoked and rotated keys lose data access. An SDK key cannot issue or revoke other keys. Concurrent rotation yields one replacement. | Scoped key lifecycle in `eabc583` (MLR-0198). |
| Callback authenticity | Unauthenticated feedback is quarantined and cannot project a complaint. The trusted fixture delivery still projects remote acceptance. | Regression in 3f3a3bb, scoped SES worker wiring in cd3b5a0 and durable complaint/bounce processing in 8ba9323. |
| Header and recipient boundaries | Validation rejects header control characters, recipient list syntax and invalid fixture destinations, with positive checks for permitted recipients. | Current RecipientValidator and the MLR-0173 regression. |
| Outbound webhook destination checks | HTTPS allowlisting, public address pinning, private address rejection, rebinding rejection, redirect refusal and bounded timeout are exercised through fixture resolvers and transports. | Allowlisted dispatcher in c7d85db (MLR-0164). |
| Unsubscribe integrity | A malformed, tampered or expired token cannot mutate consent. A valid POST uses the token scope, persists one withdrawal across equivalent repeats and omits the token and recipient from the response. GET is read-only. Default-off and missing-store behavior are covered. | One-click endpoints in d335765 (MLR-0151), plus the MLR-0173 regression. |

## Test receipt

From services/mailer, ran the following with .NET SDK 11.0.101:

```powershell
dotnet test tests/Mailer.Tests/Mailer.Tests.csproj --no-restore --filter 'FullyQualifiedName~SecurityIsolationTests|FullyQualifiedName~DeveloperKeyEndpointTests|FullyQualifiedName~WebhookDispatcherTests|FullyQualifiedName~UnsubscribeEndpointTests|FullyQualifiedName~ExternalTenantIsolationTests|FullyQualifiedName~RecipientValidatorTests' --verbosity quiet --logger 'trx;LogFileName=security-gate.trx' --results-directory '../../autopilot/.state/mailer/MLR-0174-651ac44'
```

Exit 0. **95 passed, 0 failed, 0 skipped**. Counts were 5 security isolation, 11 developer key, 23 webhook dispatch, 6 unsubscribe, 2 external tenant isolation and 48 recipient validation. Local TRX SHA-256: 73dbbdc45a24315fa4c3e99836a8f5b5fc02703ef9e704bb5c5006a5c273ad7d. The compiler reported a stale Visual Studio native-library search path while building the test projects. Tests completed successfully.

No high or critical finding was identified within these verified local controls. This run covers local application behavior. Live provider authenticity, deployed configuration and operational activation each require their own qualification. This evidence is submitted for separate exact-revision review.
