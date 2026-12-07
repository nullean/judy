# Tune a search that builds its request in code

Your search is not a template. The request depends on the query: it runs a typo retry, splits words, adds a rescore, picks a
retriever. judy still measures it, because a `builder` target runs your own code to build each request. This guide covers
measuring, finding what to change, and what `suggest` can and cannot do for you.

## 1. Measure the real code

A builder is a small command that reads a query on stdin and prints the request as JSON. judy sends the request itself, so it
records exactly what was sent. See [Dynamic query building](../workflow/dynamic-queries.md) for the protocol.

```yaml
targets:
  full: {builder: {cluster: docs, command: [dotnet, build-request.dll, --path, full], lifetime: process}}
```

If your search sends a second request when the first page is empty, the builder lists it under `retries`, and judy sends it
exactly as your code would. The numbers then match production.

Everything else works the same on a builder: `judy run`, `triage`, `judge`, `diagnose` and `compare`.

## 2. Find what to change

Follow [Find out what is wrong](find-what-is-wrong.md). `diagnose` works on a builder and sees the request your code built, so
it can name the clause. It does not see the missing page's text on a builder, only the results.

## 3. Try a weight without editing code

Pass a parameter to your builder from the command line and compare:

```sh
judy compare full full:title_boost=4 --set my.judgements.yaml
```

The builder receives `title_boost` in `params`, builds a different request, and judy pairs every query before and after. This is
the fastest way to test a weight, and it needs no model.

To test the builder itself in your own test project instead of the command line, see [Use judy from .NET tests](../workflow/dotnet-tests.md).

## 4. `suggest`: when it works and when it does not

`judy suggest` asks a model to rewrite a request template. For a builder, judy first **derives** a template: it asks the builder
for the request of a stand-in query, turns the query text into `{{query}}`, then checks the template against probe queries of
one, three and eight words. The template is kept only if it equals what the builder builds for each.

```sh
judy suggest my.judgements.yaml --target full --variants 3 --dry-run
```

judy refuses, and tells you why, when the builder:

- builds a different request for a one-word query than for an eight-word one;
- rewrites or splits the query text, so the text does not appear unchanged in the request;
- answers ES|QL, or names no index.

For those, use `diagnose` and a parameter comparison. A builder with `retries` works: the retries go into the template under
`_judy_retries`.

A variant is a proposal. Make the change in your code, then follow [Did my change help?](did-my-change-help.md) on every set.
