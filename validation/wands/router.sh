#!/bin/bash
# A query builder that goes semantic only for queries of MIN_WORDS (default 3) or more words, and lexical otherwise. It states
# its mode so judy does not have to infer it. Needs jq. judy builder protocol v1: one JSON line in, one JSON line out that echoes the id.
SRC='["product_id","product_name","product_class","product_description"]'
while IFS= read -r line; do
  echo "$line" | jq -c --argjson min "${MIN_WORDS:-3}" --argjson src "$SRC" '
    (.query | split(" ") | map(select(length > 0)) | length) as $words
    | if $words >= $min
      then {id: .id, mode: "semantic", dsl: {size: .size, _source: $src, query: {semantic: {field: "product_semantic", query: .query}}}}
      else {id: .id, mode: "lexical", dsl: {size: .size, _source: $src, query: {multi_match: {query: .query, fields: ["product_name^3","product_class^2","category_hierarchy","product_description","product_features"]}}}}
      end'
done
