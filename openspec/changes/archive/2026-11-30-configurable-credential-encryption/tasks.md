## 1. Configuration and persistence

- [x] 1.1 Add default-on Authentication.EncryptCredentials and wire server and standalone composition consistently.
- [x] 1.2 Support plaintext JSON with existing atomic persistence and reject unreadable modes without conversion or mutation.
- [x] 1.3 Update CLI success/help/error messages and storage documentation.

## 2. Verification

- [x] 2.1 Add contract tests for defaults, plaintext and encrypted persistence, mismatches, legacy plaintext-mode refusal, and successful replacement login.
- [x] 2.2 Mutation-check the new contracts and run the non-integration test suite.
- [x] 2.3 Verify composed offline CLI behavior in an isolated directory and validate OpenSpec artifacts.
- [x] 2.4 Run a real Codex complex tool task through plaintext credential storage and inspect the matching client-owned dispatch log before shipping.

## 3. PR review follow-up

- [x] 3.1 Include sanitized execution evidence and the completed cross-platform AOT CI outcome in the review snapshot.
- [x] 3.2 Keep offline status/logout independent of next-login provider validation; add regression and isolated CLI verification.
