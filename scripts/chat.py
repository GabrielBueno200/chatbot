#!/usr/bin/env python3
"""Interactive CLI to chat with the debounced chatbot.

Architecture mimicked by this script:
    You (CLI)  --POST /messages-->  Chatbot API  --webhook-->  This script (HTTP server)
                                          |                          |
                                          v                          v
                                    debounces & calls IA        prints reply

The script runs an HTTP server on WEBHOOK_PORT (default 5555) so the API can
dispatch AI responses back. The API's docker-compose config points its
MessageDispatcher__WebhookUrl to http://host.docker.internal:5555/webhook by
default.

Send messages freely — type and hit Enter, responses arrive asynchronously
via the webhook (may be grouped by the API's debounce logic).

Usage:
    python3 scripts/chat.py
    python3 scripts/chat.py --base http://... --port 5555

Commands:
    /history   print the full conversation from the server
    /quit      exit
"""

from __future__ import annotations

import argparse
import json
import signal
import sys
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from typing import Optional

import requests


class ChatClient:
    def __init__(self, base_url: str) -> None:
        self.base_url = base_url.rstrip("/")
        self.conversation_id: Optional[str] = None

    def create_conversation(self) -> str:
        r = requests.post(f"{self.base_url}/api/conversations", timeout=10)
        r.raise_for_status()
        self.conversation_id = r.json()["conversationId"]
        return self.conversation_id

    def send(self, text: str) -> None:
        assert self.conversation_id
        r = requests.post(
            f"{self.base_url}/api/conversations/{self.conversation_id}/messages",
            json={"text": text},
            timeout=10,
        )
        if r.status_code == 404:
            raise RuntimeError("conversation not found")
        r.raise_for_status()

    def history(self) -> list[dict]:
        assert self.conversation_id
        r = requests.get(f"{self.base_url}/api/conversations/{self.conversation_id}", timeout=10)
        r.raise_for_status()
        return r.json().get("messages", [])


def bold(s: str) -> str:  return f"\033[1m{s}\033[0m"
def dim(s: str) -> str:   return f"\033[2m{s}\033[0m"
def cyan(s: str) -> str:  return f"\033[36m{s}\033[0m"
def green(s: str) -> str: return f"\033[32m{s}\033[0m"
def red(s: str) -> str:   return f"\033[31m{s}\033[0m"


PROMPT = cyan("you  ▸ ")


def print_above_prompt(text: str) -> None:
    """Print above the current input line without wrecking it too much."""
    sys.stdout.write("\r\033[K")
    sys.stdout.write(text + "\n")
    sys.stdout.write(PROMPT)
    sys.stdout.flush()


class WebhookHandler(BaseHTTPRequestHandler):
    expected_conversation_id: str = ""

    def do_POST(self):
        length = int(self.headers.get("Content-Length", 0))
        raw = self.rfile.read(length) if length else b"{}"
        try:
            payload = json.loads(raw or b"{}")
        except json.JSONDecodeError:
            self.send_response(400)
            self.end_headers()
            return

        cid = payload.get("conversationId", "")
        text = payload.get("text", "")
        if cid == self.expected_conversation_id:
            print_above_prompt(green(f"bot  ▸ {text}"))
        else:
            print_above_prompt(dim(f"[webhook] ignored msg for other conversation {cid}"))

        self.send_response(204)
        self.end_headers()

    def log_message(self, format, *args):
        return


def start_webhook_server(port: int) -> ThreadingHTTPServer:
    server = ThreadingHTTPServer(("0.0.0.0", port), WebhookHandler)
    t = threading.Thread(target=server.serve_forever, daemon=True)
    t.start()
    return server


def handle_history(client: ChatClient) -> None:
    for m in client.history():
        role = m["role"]
        text = m["contents"]["text"]
        prefix = cyan("you  ▸") if role == "user" else green("bot  ▸")
        print(f"{prefix} {text}")


def run_chat(base_url: str, port: int) -> None:
    client = ChatClient(base_url)
    try:
        cid = client.create_conversation()
    except requests.RequestException as e:
        print(red(f"cannot connect to {base_url}: {e}"))
        sys.exit(1)

    WebhookHandler.expected_conversation_id = cid
    server = start_webhook_server(port)

    print(bold(f"conversa criada: {cid}"))
    print(dim(f"webhook local escutando em http://0.0.0.0:{port}/webhook"))
    print(dim("dica: manda várias mensagens seguidas — o debounce agrupa e a IA responde uma vez"))
    print(dim("comandos: /history   /quit"))
    print()

    try:
        while True:
            try:
                line = input(PROMPT).strip()
            except (EOFError, KeyboardInterrupt):
                print()
                break

            if not line:
                continue
            if line in ("/quit", "/exit"):
                break
            if line == "/history":
                handle_history(client)
                continue
            if line.startswith("/"):
                print(red(f"comando desconhecido: {line}"))
                continue

            try:
                client.send(line)
                sys.stdout.write(dim("  → sent\n"))
                sys.stdout.flush()
            except requests.HTTPError as e:
                print(red(f"erro enviando: {e}"))
    finally:
        server.shutdown()
        server.server_close()

    print(dim(f"conversa {cid} encerrada."))


def main() -> None:
    parser = argparse.ArgumentParser(description="chat CLI with the debounced chatbot")
    parser.add_argument("--base", default="http://localhost:8080", help="API base URL")
    parser.add_argument("--port", type=int, default=5555, help="local webhook port")
    args = parser.parse_args()
    signal.signal(signal.SIGINT, signal.default_int_handler)
    run_chat(args.base, args.port)


if __name__ == "__main__":
    main()
