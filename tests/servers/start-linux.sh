#!/usr/bin/env bash
# Starts OpenSSH (SFTP/SCP, port 2222), FTP (2121), FTPS (2990) and WebDAV (8081) on 127.0.0.1 for the protocol tests
# and prints the environment variables that LanDrive.Protocols.Tests reads. Needs root (CI runner).
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
sudo apt-get update -qq >/dev/null
sudo apt-get install -y -qq openssh-server >/dev/null
python3 -m pip install --quiet --break-system-packages pyftpdlib pyopenssl wsgidav cheroot >&2
id ldtest >/dev/null 2>&1 || sudo useradd -m -s /bin/bash ldtest
echo 'ldtest:Test-Pass1' | sudo chpasswd
sudo mkdir -p /run/sshd /srv/ld/ftp /srv/ld/dav
sudo chmod 777 /srv/ld/ftp /srv/ld/dav
cat > /tmp/sshd_config <<CONF
Port 2222
ListenAddress 127.0.0.1
HostKey /etc/ssh/ssh_host_ed25519_key
PasswordAuthentication yes
KbdInteractiveAuthentication no
UsePAM yes
Subsystem sftp internal-sftp
PidFile /tmp/sshd.pid
CONF
sudo ssh-keygen -A >/dev/null
sudo /usr/sbin/sshd -f /tmp/sshd_config
openssl req -x509 -newkey rsa:2048 -nodes -keyout /tmp/ftps.pem -out /tmp/ftps.pem -days 2 -subj "/CN=localhost" 2>/dev/null
nohup python3 "$here/ftpd.py" /srv/ld/ftp 2121 plain >/tmp/ftp.log 2>&1 &
nohup python3 "$here/ftpd.py" /srv/ld/ftp 2990 tls /tmp/ftps.pem >/tmp/ftps.log 2>&1 &
nohup python3 -m wsgidav.server.server_cli --host 127.0.0.1 --port 8081 --root /srv/ld/dav --auth anonymous >/tmp/dav.log 2>&1 &
for port in 2222 2121 2990 8081; do
  for _ in $(seq 1 50); do (exec 3<>/dev/tcp/127.0.0.1/$port) 2>/dev/null && break; sleep 0.2; done
done
cat <<ENV
LANDRIVE_TEST_SFTP=127.0.0.1:2222:ldtest:Test-Pass1
LANDRIVE_TEST_SCP=127.0.0.1:2222:ldtest:Test-Pass1
LANDRIVE_TEST_FTP=127.0.0.1:2121:ftpuser:ftppass
LANDRIVE_TEST_FTPS=127.0.0.1:2990:ftpuser:ftppass
LANDRIVE_TEST_WEBDAV=http://127.0.0.1:8081/
ENV
