# Trust the model's labels in bulk

`judy judge` can rate hundreds of pages. Reading every one is slow, and most of them are easy. Calibration tells you which grades
the model gets right, so you read only where it does not. It sends no model call.

`judy guide` does these steps for you when more than 30 grades wait. See [Review many grades](use-the-guide.md#review-many-grades).

## 1. Review a sample

```sh
judy review shop.judgements.yaml --calibrate --sample 30
```

judy picks 30 labels nobody has looked at, taking turns between the grades the model gave, so a rare grade is not drowned by a
common one. The pick is the same every time. For each, you approve it (`a`), reject it (`r`) or skip it (`s`). An approved label
counts as a human rating; a rejected one is ignored.

## 2. Read the report

```text
agreement between the model and you, by the grade the model gave:
  grade 0: you agreed with 11 of 11 reviewed (100%), 140 waiting
      safe to approve in bulk: judy review shop.judgements.yaml --approve-grade 0
  grade 2: you agreed with 5 of 8 reviewed (63%), 22 waiting
      too few reviewed to say: review 2 more with judy review shop.judgements.yaml --calibrate
  grade 3: you agreed with 6 of 11 reviewed (55%), 30 waiting
      the model is wrong too often here: review these one by one with judy review shop.judgements.yaml
```

The numbers above are illustrative. A grade is **safe to approve in bulk** when you reviewed at least 10 of it and agreed with
95% or more. With fewer than 10 reviewed, the sample says too little. Below 95%, the model is wrong too often on that grade.

## 3. Approve what is safe

```sh
judy review shop.judgements.yaml --approve-grade 0
```

This approves every label of grade 0 nobody has looked at. judy refuses if the grade is not safe yet; `--force` overrides that,
and you then own the risk.

## 4. Read the rest

Run `judy review shop.judgements.yaml` for the labels that remain. Usually these are the high grades and the ones near a
boundary, which is where a person adds the most.

## Limits

- The agreement is measured on a sample of about 30. It is a guide, not a proof: a grade with 10 reviews and no rejection can
  still be wrong 1 time in 10.
- It is per grade the model gave, not per query. A model can be reliable on easy queries and wrong on odd ones inside one grade.
  Look at the tags of the queries you reject.
- Approving in bulk makes the labels count as human ratings, so a wrong one now moves your scores as a person's rating would.
