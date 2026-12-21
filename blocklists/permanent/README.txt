# ==============================================================================
# ENKRATEIA — PERMANENT 24/7 NUCLEAR BLOCKLIST FOLDER
# ==============================================================================
#
# Drop any domain blocklist files (.txt, .csv, or .list) into this folder.
#
# HOW IT WORKS:
# 1. Every domain discovered in this folder is blocked 24/7 at the OS level
#    inside C:\Windows\System32\drivers\etc\hosts under the managed section:
#        # >>> ENKRATEIA PERMANENT <<<
# 2. These domains remain strictly blocked AT ALL TIMES — including during
#    Dopamine Breaks and when Enkrateia is in IDLE mode (no study session).
# 3. Upon installation (scripts\install-enkrateia.ps1), this folder is synced to:
#        C:\ProgramData\Enkrateia\blocklists\permanent\
#    and locked down with strict NTFS ACLs (writable ONLY by NT AUTHORITY\SYSTEM).
# 4. New files can only be synced or reloaded while Enkrateia is in IDLE state
#    (never during an active Study Session or Dopamine Break).
#
# SUPPORTED FILE FORMATS (.txt, .csv, .list):
# - Plain domains (one per line):
#       example.com
#       badsite.org
# - Hosts-formatted lines:
#       0.0.0.0 example.com
#       127.0.0.1 another-site.net
# - Full URLs (schemes, ports, and paths are automatically stripped):
#       https://sub.example.com/some/path
# - CSV lines (valid domain columns are automatically extracted):
#       example.com,adult
# - Comments starting with '#' or '//' and blank lines are ignored.
# - Apex domains automatically cover both 'example.com' and 'www.example.com'.
# - Reserved loopback hostnames (localhost, broadcasthost, etc.) are safely ignored.
# - Note: This README.txt file is automatically ignored by the domain parser.
# ==============================================================================
