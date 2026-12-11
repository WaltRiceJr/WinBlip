#!/usr/bin/env python3
"""Build a small, invented Messages database for the real-bridge tests.

    python3 make_chatdb.py <home>

Writes <home>/Library/Messages/chat.db with the columns Blip's `imsg` reads, plus one
attachment file under <home>/Library/Messages/Attachments. Run the bridge tools with
HOME=<home> and they see this instead of a real person's messages. Every number is in
the 555-01xx range reserved for fiction.
"""
import os
import sqlite3
import struct
import sys
import time
import zlib

APPLE_EPOCH = 978307200


def apple_ns(minutes_ago: float) -> int:
    return int((time.time() - minutes_ago * 60 - APPLE_EPOCH) * 1e9)


def tiny_png(w=64, h=48) -> bytes:
    def chunk(tag, data):
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)
    raw = b"".join(b"\x00" + bytes((40, 120, 220)) * w for _ in range(h))
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(raw)) + chunk(b"IEND", b""))


def main() -> None:
    home = os.path.abspath(sys.argv[1])
    store = os.path.join(home, "Library", "Messages")
    os.makedirs(os.path.join(store, "Attachments", "ab", "01"), exist_ok=True)
    photo = os.path.join(store, "Attachments", "ab", "01", "IMG_0001.png")
    with open(photo, "wb") as f:
        f.write(tiny_png())

    db = os.path.join(store, "chat.db")
    for suffix in ("", "-wal", "-shm"):
        if os.path.exists(db + suffix):
            os.remove(db + suffix)
    con = sqlite3.connect(db)
    con.executescript("""
        CREATE TABLE chat (
          ROWID INTEGER PRIMARY KEY, guid TEXT, style INTEGER, chat_identifier TEXT, service_name TEXT,
          room_name TEXT, display_name TEXT, group_id TEXT, original_group_id TEXT, is_filtered INTEGER DEFAULT 0,
          is_blackholed INTEGER DEFAULT 0, last_read_message_timestamp INTEGER DEFAULT 0, properties BLOB
        );
        CREATE TABLE handle (ROWID INTEGER PRIMARY KEY, id TEXT, service TEXT);
        CREATE TABLE message (
          ROWID INTEGER PRIMARY KEY, guid TEXT, text TEXT, attributedBody BLOB, handle_id INTEGER DEFAULT 0,
          service TEXT, date INTEGER, date_read INTEGER DEFAULT 0, date_delivered INTEGER DEFAULT 0,
          is_delivered INTEGER DEFAULT 0, is_from_me INTEGER DEFAULT 0, is_read INTEGER DEFAULT 0, error INTEGER DEFAULT 0,
          item_type INTEGER DEFAULT 0, date_edited INTEGER DEFAULT 0, date_retracted INTEGER DEFAULT 0,
          message_summary_info BLOB, schedule_type INTEGER DEFAULT 0, schedule_state INTEGER DEFAULT 0,
          associated_message_type INTEGER DEFAULT 0, associated_message_guid TEXT, associated_message_emoji TEXT,
          thread_originator_guid TEXT, thread_originator_part TEXT, expressive_send_style_id TEXT,
          is_audio_message INTEGER DEFAULT 0, balloon_bundle_id TEXT, payload_data BLOB,
          account TEXT, destination_caller_id TEXT, group_title TEXT, group_action_type INTEGER DEFAULT 0
        );
        CREATE TABLE chat_message_join (chat_id INTEGER, message_id INTEGER, message_date INTEGER DEFAULT 0);
        CREATE TABLE chat_handle_join (chat_id INTEGER, handle_id INTEGER);
        CREATE TABLE attachment (
          ROWID INTEGER PRIMARY KEY, guid TEXT, filename TEXT, uti TEXT, mime_type TEXT, transfer_name TEXT,
          total_bytes INTEGER DEFAULT 0, is_sticker INTEGER DEFAULT 0, sticker_user_info BLOB, attribution_info BLOB,
          emoji_image_short_description TEXT, transfer_state INTEGER DEFAULT 5
        );
        CREATE TABLE message_attachment_join (message_id INTEGER, attachment_id INTEGER);
        CREATE TABLE chat_recoverable_message_join (chat_id INTEGER, message_id INTEGER, delete_date INTEGER);
    """)

    alice, bob, carol = "+15555550111", "+15555550112", "carol@example.com"
    group = "chat900000000000000001"
    con.executemany("INSERT INTO handle VALUES (?,?,?)",
                    [(1, alice, "iMessage"), (2, bob, "SMS"), (3, carol, "iMessage")])
    con.executemany(
        "INSERT INTO chat (ROWID, guid, style, chat_identifier, service_name, room_name, display_name, group_id) VALUES (?,?,?,?,?,?,?,?)",
        [(1, f"iMessage;-;{alice}", 45, alice, "iMessage", None, "", "G-ALICE"),
         (2, f"SMS;-;{bob}", 45, bob, "SMS", None, "", "G-BOB"),
         (3, f"iMessage;+;{group}", 43, group, "iMessage", group, "Fixture Group", "G-GROUP")])
    con.executemany("INSERT INTO chat_handle_join VALUES (?,?)", [(1, 1), (2, 2), (3, 1), (3, 3)])

    rows = []

    def msg(rowid, chat, minutes_ago, text, from_me=False, handle=0, service="iMessage", **extra):
        date = apple_ns(minutes_ago)
        row = dict(ROWID=rowid, guid=f"GUID-{rowid:04d}", text=text, handle_id=handle, service=service, date=date,
                   is_from_me=int(from_me), is_read=1)
        row.update(extra)
        rows.append((chat, row))

    # Alice: a DM with a reply, a tapback, a delivered + read send, a photo and two unread.
    msg(101, 1, 300, "Did you see the fixture?", handle=1)
    msg(102, 1, 299, "I did. It's all invented.", from_me=True, is_delivered=1, date_read=apple_ns(298))
    msg(103, 1, 298, "Loved “I did. It's all invented.”", handle=1,
        associated_message_type=2000, associated_message_guid="p:0/GUID-0102")
    msg(104, 1, 120, "Replying inline", handle=1, thread_originator_guid="GUID-0102", thread_originator_part="0:0:25")
    msg(105, 1, 60, "￼", handle=1)                                   # the photo
    msg(106, 1, 10, "Unread one \U0001F600", handle=1, is_read=0)
    msg(107, 1, 9, "Unread two", handle=1, is_read=0)
    # Bob: SMS, last word is ours and failed.
    msg(201, 2, 500, "Green bubble here", handle=2, service="SMS")
    msg(202, 2, 499, "Got it", from_me=True, service="SMS", error=22)
    # The group.
    msg(301, 3, 200, "Group hello", handle=1)
    msg(302, 3, 199, "Hello from Carol", handle=3)
    msg(303, 3, 198, "And from me", from_me=True, is_delivered=1)
    # A rename row: an announcement, not a message. It must never surface as a bubble.
    msg(304, 3, 197, None, handle=1, item_type=2)

    for chat, row in rows:
        cols = ", ".join(row)
        con.execute(f"INSERT INTO message ({cols}) VALUES ({', '.join('?' * len(row))})", list(row.values()))
        con.execute("INSERT INTO chat_message_join VALUES (?,?,?)", (chat, row["ROWID"], row["date"]))

    con.execute(
        "INSERT INTO attachment (ROWID, guid, filename, uti, mime_type, transfer_name, total_bytes) VALUES (?,?,?,?,?,?,?)",
        (9001, "ATT-9001", "~/Library/Messages/Attachments/ab/01/IMG_0001.png", "public.png", "image/png",
         "IMG_0001.png", os.path.getsize(photo)))
    con.execute("INSERT INTO message_attachment_join VALUES (105, 9001)")
    con.commit()
    con.close()
    print(db)


if __name__ == "__main__":
    main()
