## API contract

`GET /api/stories/best?qtyStories=10`

- Request between 1 and 500 stories; fewer may be returned if the provider supplies fewer.
- Ranking: score descending, publication time descending, ID ascending.
- HTTP 401 for missing/invalid JWT, HTTP 403 for insufficient permissions.
- HTTP 400 for invalid quantity; HTTP 503 when no usable snapshot can be obtained through the normal refresh path.
- Response body remains a JSON array.

```json
[
  {
    "id": 123,
    "title": "Example story",
    "uri": "https://example.com/story",
    "postedBy": "user",
    "time": "2026-08-16T10:00:00+00:00",
    "score": 123,
    "commentCount": 42
  }
]
```

| Response header | Meaning |
| --- | --- |
| X-Data-Origin | Cache, Local (PostgreSQL), or External (Hacker News) |
| X-Data-Fetched-At | Original retrieval timestamp in UTC |
| X-Data-Is-Stale | Whether the freshness interval has elapsed |
