#!/bin/bash
# judy builder protocol v1: one JSON line in, one JSON line out that echoes the id. Needs jq.
while IFS= read -r line; do
  echo "$line" | jq -c '{id: .id, dsl: {size: .size, _source: ["url","title","body"], query: {multi_match: {query: .query, fields: ["title^2","body"]}}}}'
done
