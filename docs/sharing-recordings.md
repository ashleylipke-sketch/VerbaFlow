# Sending a link to a meeting's video or sound

People outside VerbaFlow can be sent a link that lets them watch or download a recording, together with the minutes.

## How to send it

1. Open the recording and choose **Export ▾ → Email…**.
2. Tick **Include a link to watch or download the video** (or "the recording" for sound only).
3. Send it the usual way: put it in your Outlook or Gmail drafts, download it as an email file, or choose **Or send it from VerbaFlow instead**.

The email carries the minutes as an attachment, as before, plus a line such as:

> Watch or download the video here (the link works until 8 January 2027):
> https://…/watch/…

The person who opens it sees a simple page with the name of the meeting, a player and a **Download** button. They do not need a VerbaFlow account.

## Who may send a link

The recording's owner (the person who recorded or imported it), administrators and department admins who may export it, and anyone given the audio download right. Typists, attendees and colleagues in the same department cannot pass the recording on.

## How long a link works, and stopping it

- A link works for **30 days**. An installation can change this with the setting `Sharing:LinkDays` (1 to 90).
- **Links sent so far** (under the tick box) lists every link for the recording, who made it and until when it works, with **Stop this link**.
- A link also stops when the recording is deleted, or when the retention rules remove its sound or video.
- A link made for an email that could not be sent is stopped straight away.

## What is recorded

History shows `recording.shared` (how it was sent, how many people, until when), `recording.share_opened` each time the page is opened or the file downloaded (by "link"), and `recording.share_stopped`. The `item.emailed` and draft entries say `recordingLink`.

Only a fingerprint (SHA-256) of the secret part of the link is stored, so nobody can rebuild a link from VerbaFlow's data. Anyone who has the link can open it, so send it only to the people who should see it.

## Only while VerbaFlow is online

The link uses VerbaFlow's own address (`Notifications:SiteAddress`). While VerbaFlow runs only on your computer (http://localhost:5044), the links work on that computer only, and the Email panel says so. They work for others once VerbaFlow is online.
