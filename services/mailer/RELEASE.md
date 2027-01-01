# Mailer Windows release qualification

Mailer standalone CI verifies a bundle containing the API, outbound worker, feedback worker and static portal. A protected `main` producer publishes `mailer-windows-release-<revision>-<attempt>` only after the existing backend job and Windows bundle checks pass. Pull requests build and verify the same layout without publishing a release artifact. CI also retains its existing standalone feedback-worker artifact.

Each component has a `runtime.zip` and `manifest.json`. The top-level release manifest identifies the repository, exact source ref and commit, producer run and attempt, and component receipt digests. Each receipt verifies the matching archive SHA-256, byte length, runtime and entry file. Development and machine-owned settings stay outside the archives. The package verifier requires the expected producer identity and all four components:

```powershell
./scripts/package-mailer-release.ps1 -Verify -OutputPath $bundle `
  -Revision $canonicalRevision -SourceRef 'refs/heads/main' `
  -RunId $producerRun -RunAttempt $producerAttempt
```

Use the newest successful exact protected-main producer and verify its artifact digest before passing component archives to the existing Coefficiant Neev release controller. The bundle alone authorizes no host change. The controller must have approved Mailer component profiles with the exact roots, services, site bindings and health checks. Before enrolling the host, qualify the production database and migrations, PostgreSQL TLS, protected runtime configuration and service identities, and the approved provider and feedback route. Keep workers disabled during staged validation. The outbound local fixture mode is for isolated tests.

Use the controller's qualified staging, health probes and rollback for each enrolled component. Record the previous deployed canonical revision, package digest and backup receipt before activation, and preserve machine-owned configuration outside the swapped directories. Revert using that verified prior artifact if activation health fails. Review database restore or forward migration separately from binary rollback.
