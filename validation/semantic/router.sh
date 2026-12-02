#!/bin/bash
# A query builder that goes semantic only for queries of three or more words, and lexical otherwise: the common pattern for
# short queries, where semantic retrieval adds noise. It states its mode so judy does not have to infer it. Needs jq.
# judy builder protocol v1: one JSON line in, one JSON line out that echoes the id.
while IFS= read -r line; do
  echo "$line" | jq -c --argjson min "${MIN_WORDS:-3}" '
    (.query | split(" ") | map(select(length > 0)) | length) as $words
    | if $words >= $min
      then {id: .id, mode: "semantic", dsl: {size: .size, _source: ["url","title","body"], query: {semantic: {field: "body_semantic", query: .query}}}}
      else {id: .id, mode: "lexical", dsl: {size: .size, _source: ["url","title","body"], query: {multi_match: {query: .query, fields: ["title^2","body"]}}}}
      end'
done
