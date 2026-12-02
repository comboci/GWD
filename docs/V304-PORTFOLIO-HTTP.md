# NSP Portfolio — HTTP-only in GWD V304

1. Download the verified Portfolio 0.4.3+ HTTP artifact and extract it. Run GWD V304 as Administrator on the IIS server.
2. File > NSP Portfolio HTTP (5088)... (not New Project, Auto Deploy or generic Fast IIS Update).
3. Select the artifact's publish directory; retain separate hosting/data/backup roots, enter the actual local IPv4 as IPAddress and HttpHost, local SQL instance and authorized Windows manager(s)/group(s). Leave reader empty if not needed.
4. Validate > Check / Plan. Install > Check / Plan > Apply. InitializeSql > Check / Plan > Apply. Activate > Check / Plan > Apply. Health must match the verified release identity. Do not retry blindly after partial install failure.
5. Update (new verified publish folder) or Rollback (retained release ID), each Plan then Apply. Backup and RestoreDrill remain dedicated operations. No generic SQL db_owner provisioning. No HTTPS, certificate, redirect or port 80 change.
6. Owner prerequisites: IIS Windows Authentication, .NET 10 Hosting Bundle, SQL local instance and trusted SQL connection, approved Windows identities, LAN firewall scope. HTTP is unencrypted; do not expose publicly.
7. Actual IIS on the owner server and integrated SQL/Windows identity acceptance must be validated. The CI fixture checks isolated IIS mechanics, not real Portfolio SQL on Windows. Older packages 0.4.2 or HTTPS are not accepted by this workflow.
