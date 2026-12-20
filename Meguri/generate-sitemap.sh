#!/usr/bin/env bash
set -euo pipefail

script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
output_file="${SITEMAP_OUTPUT:-$script_dir/wwwroot/sitemap.xml}"
site_base_url="${SITE_BASE_URL:-https://meguri.fans}"
appsettings_file="${APPSETTINGS_FILE:-$script_dir/appsettings.json}"

command -v python3 >/dev/null 2>&1 || { echo "python3 is required." >&2; exit 1; }

python3 - "$appsettings_file" "$output_file" "$site_base_url" <<'PYTHON'
import json
import os
import re
import subprocess
import sys
import tempfile
import urllib.parse
import xml.etree.ElementTree as ET

appsettings_file, output_file, base_url = sys.argv[1:]
parts = urllib.parse.urlsplit(base_url)
if (parts.scheme not in ("http", "https") or not parts.netloc or parts.username or parts.password
		or parts.path not in ("", "/") or parts.query or parts.fragment):
	raise SystemExit("SITE_BASE_URL must be an absolute HTTP(S) URL without credentials, path, query, or fragment.")

def remove_json_comments(text):
	result = []
	index = 0
	in_string = False
	escaped = False
	while index < len(text):
		char = text[index]
		next_char = text[index + 1] if index + 1 < len(text) else ""
		if in_string:
			result.append(char)
			if escaped:
				escaped = False
			elif char == "\\":
				escaped = True
			elif char == '"':
				in_string = False
			index += 1
		elif char == '"':
			in_string = True
			result.append(char)
			index += 1
		elif char == "/" and next_char == "/":
			while index < len(text) and text[index] not in "\r\n":
				result.append(" ")
				index += 1
		elif char == "/" and next_char == "*":
			result.extend("  ")
			index += 2
			while index < len(text) and text[index:index + 2] != "*/":
				result.append("\n" if text[index] == "\n" else " ")
				index += 1
			if index >= len(text):
				raise ValueError("Unterminated block comment in appsettings file.")
			result.extend("  ")
			index += 2
		elif char == ",":
			next_index = index + 1
			while next_index < len(text) and text[next_index].isspace():
				next_index += 1
			if next_index < len(text) and text[next_index] in "}]":
				index += 1
			else:
				result.append(char)
				index += 1
		else:
			result.append(char)
			index += 1
	return "".join(result)

def parse_connection_string(connection_string):
	values = {}
	index = 0
	while index < len(connection_string):
		while index < len(connection_string) and connection_string[index] in "; \t\r\n":
			index += 1
		if index == len(connection_string):
			break
		key_start = index
		while index < len(connection_string) and connection_string[index] not in "=;":
			index += 1
		if index == len(connection_string) or connection_string[index] != "=":
			raise ValueError("Invalid key/value pair in ConnectionStrings:DefaultConnection.")
		key = connection_string[key_start:index].strip().lower().replace(" ", "").replace("_", "")
		index += 1
		while index < len(connection_string) and connection_string[index] in " \t":
			index += 1
		if index < len(connection_string) and connection_string[index] in "\"'":
			quote = connection_string[index]
			index += 1
			value = []
			while index < len(connection_string):
				char = connection_string[index]
				if char == quote:
					if index + 1 < len(connection_string) and connection_string[index + 1] == quote:
						value.append(quote)
						index += 2
						continue
					index += 1
					break
				if char == "\\" and index + 1 < len(connection_string) and connection_string[index + 1] in (quote, "\\"):
					index += 1
				value.append(connection_string[index])
				index += 1
			else:
				raise ValueError("Unterminated quoted value in ConnectionStrings:DefaultConnection.")
			values[key] = "".join(value)
			while index < len(connection_string) and connection_string[index] in " \t":
				index += 1
			if index < len(connection_string) and connection_string[index] != ";":
				raise ValueError("Invalid quoted value in ConnectionStrings:DefaultConnection.")
		else:
			value_start = index
			while index < len(connection_string) and connection_string[index] != ";":
				index += 1
			values[key] = connection_string[value_start:index].strip()
	return values

with open(appsettings_file, encoding="utf-8-sig") as source:
	settings = json.loads(remove_json_comments(source.read()))
connection_string = settings.get("ConnectionStrings", {}).get("DefaultConnection")
if not connection_string:
	raise SystemExit(f"ConnectionStrings:DefaultConnection is missing from {appsettings_file}.")

connection = parse_connection_string(connection_string)
def find_value(*keys):
	for key in keys:
		normalized = key.lower().replace(" ", "").replace("_", "")
		if connection.get(normalized):
			return connection[normalized]
	return ""

host = find_value("host", "server", "hostname")
port = find_value("port") or "5432"
database = find_value("database", "initial catalog")
username = find_value("username", "user id", "userid", "uid")
password = find_value("password", "pwd")
if not all((host, database, username, password)):
	raise SystemExit("ConnectionStrings:DefaultConnection must include server, database, username, and password.")
if not port.isdigit() or not 1 <= int(port) <= 65535:
	raise SystemExit("ConnectionStrings:DefaultConnection has an invalid PostgreSQL port.")
if "\n" in password or "\r" in password:
	raise SystemExit("PostgreSQL password must not contain a newline.")

sql = '''
SELECT json_build_object(
	'posts', COALESCE((
		SELECT json_agg(json_build_object(
			'id', post."Id",
			'lastmod', to_char(post."UpdatedAt" AT TIME ZONE 'UTC', 'YYYY-MM-DD')
		) ORDER BY post."Id")
		FROM "Posts" AS post
		WHERE post."IsPublic" = TRUE
		  AND post."IsSexual" = FALSE
		  AND post."IsViolence" = FALSE
	), '[]'::json),
	'profiles', COALESCE((
		SELECT json_agg(user_account."UserName" ORDER BY user_account."UserName" COLLATE "C")
		FROM "AspNetUsers" AS user_account
		WHERE user_account."IsProfilePublic" = TRUE
		  AND user_account."IsWithdrawn" = FALSE
		  AND user_account."UserName" ~ '^[A-Za-z0-9_]{1,15}$'
		  AND lower(user_account."UserName") NOT IN ('details', 'index', 'edit', 'settings', 'search', 'follow')
	), '[]'::json)
)::text;
'''

def pgpass_escape(value):
	return value.replace("\\", "\\\\").replace(":", "\\:")

with tempfile.TemporaryDirectory(prefix="sitemap-") as temp_dir:
	pgpass_file = os.path.join(temp_dir, "pgpass")
	descriptor = os.open(pgpass_file, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
	with os.fdopen(descriptor, "w", encoding="utf-8") as destination:
		destination.write(":".join(pgpass_escape(value) for value in (host, port, database, username, password)) + "\n")

	environment = os.environ.copy()
	for key in ("PGHOST", "PGHOSTADDR", "PGPORT", "PGDATABASE", "PGUSER", "PGPASSWORD", "PGPASSFILE", "PGSERVICE", "PGSERVICEFILE", "PGSSLMODE"):
		environment.pop(key, None)
	environment.update({
		"PGHOST": host,
		"PGPORT": port,
		"PGDATABASE": database,
		"PGUSER": username,
		"PGPASSFILE": pgpass_file,
	})
	ssl_mode = find_value("ssl mode")
	if ssl_mode:
		environment["PGSSLMODE"] = re.sub(r"(?i)verify(full|ca)", lambda match: "verify-" + match.group(1).lower(), ssl_mode.lower())
	try:
		result = subprocess.run(
			["psql", "--no-psqlrc", "--set=ON_ERROR_STOP=1", "--tuples-only", "--no-align", "--command", sql],
			check=True,
			capture_output=True,
			text=True,
			env=environment,
		)
	except FileNotFoundError:
		raise SystemExit("psql is required.")
	except subprocess.CalledProcessError as error:
		if error.stderr:
			sys.stderr.write(error.stderr)
		raise SystemExit(error.returncode)

data = json.loads(result.stdout)

posts = data.get("posts") or []
profiles = data.get("profiles") or []
if 1 + len(posts) + len(profiles) > 50000:
	raise SystemExit("Sitemap exceeds the 50,000 URL limit; generate a sitemap index and multiple files.")

ET.register_namespace("", "http://www.sitemaps.org/schemas/sitemap/0.9")
namespace = "{http://www.sitemaps.org/schemas/sitemap/0.9}"
root = ET.Element(namespace + "urlset")

def add_url(location, lastmod=None):
	url = ET.SubElement(root, namespace + "url")
	ET.SubElement(url, namespace + "loc").text = location
	if lastmod:
		ET.SubElement(url, namespace + "lastmod").text = lastmod

origin = f"{parts.scheme}://{parts.netloc}"
add_url(origin + "/")
for post in posts:
	add_url(f"{origin}/Post/Details/{post['id']}", post["lastmod"])
for username in profiles:
	add_url(f"{origin}/Profile/{urllib.parse.quote(username, safe='')}")

directory = os.path.dirname(os.path.abspath(output_file))
os.makedirs(directory, exist_ok=True)
fd, temporary_output = tempfile.mkstemp(prefix=".sitemap-", suffix=".xml", dir=directory)
try:
	with os.fdopen(fd, "wb") as destination:
		ET.ElementTree(root).write(destination, encoding="utf-8", xml_declaration=True)
		destination.write(b"\n")
	os.replace(temporary_output, output_file)
except BaseException:
	try:
		os.unlink(temporary_output)
	except FileNotFoundError:
		pass
	raise

print(f"Generated {output_file}: {1 + len(posts) + len(profiles)} URLs")
PYTHON
