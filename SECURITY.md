# Security policy

Trignis is self-hosted and built for private networks. Do not expose the dashboard to the internet.

## Supported versions

Security fixes are released for the latest version only.

## Report a vulnerability

Do not open a public issue. Use [private vulnerability reporting](https://github.com/melosso/trignis/security/advisories/new). Include the version, the steps to reproduce, the impact and the relevant settings without secrets.

Reports are answered on a best-effort basis. Researchers who keep the details private until a fix is released are credited in the release notes.

## In scope

- Access to the dashboard or its actions without the required sign-in
- Exposure of connection strings, endpoint credentials or the payloads of failed exports
- Injection through table data, export file names or configuration values
- Delivery of changes to a destination that is not configured
- Malicious code in the repository, a release or the container image

## Out of scope

- Attacks that require access to the server, the configuration files or the encryption key
- Stored procedures and destinations that an administrator configures
- Dashboards exposed to the internet
- Malware or extensions in the browser of a user
