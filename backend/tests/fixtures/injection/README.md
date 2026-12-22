# Injection vectors

`vectors.json` is the corpus of the injection tests (VIN-311, ASVS 5.0 1.3.x): text with a line break, a control
character or a piece of the format in it (a header, `END:VCARD`, `END:VEVENT`, a Sieve string end), put into every place of
the mail, the card, the event and the script where a user's text goes. A new vector is a new object in the file, no code change.

- `id`: the name of the case, shown by the test when it fails.
- `text`: the text. JSON escapes write the control characters.
- `literal` (optional, `true`): text that is only text (percent or entity coding); it must come out exactly as it went in, never decoded.

The marker is the word `INJECTED` (a header `X-Injected` too): it may be found in a value, never as the name of a header or a property, never in
a parameter, never outside a quoted Sieve string or a comment line, and never as a second card, event or alarm.
