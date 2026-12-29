# Built with LeanCorpus

These applications use LeanCorpus for their search. They are made by their own authors, not by the LeanCorpus project.

## cxbooks

[cxbooks](https://github.com/nickprotop/cxbooks) searches your own books and documents from the terminal: PDF, EPUB, Word, HTML and text. It shows where in each book the matches are, and opens the page at the peak.

- **Author:** [nickprotop](https://github.com/nickprotop), who also maintains [SharpConsoleUI](https://github.com/nickprotop/ConsoleEx)
- **Platforms:** Windows, Linux and macOS
- **Licence:** MIT
- **How it uses LeanCorpus:** each page is one document. A search is a prefix or whole-word query for each word, and a page must match them all.

## LDOCE5 Viewer X

[LDOCE5 Viewer X](https://github.com/umlx5h/LDOCE5ViewerX) is a desktop viewer for the *Longman Dictionary of Contemporary English*, 5th Edition. It is a C# and Avalonia rewrite of an earlier Python application. You need your own copy of the dictionary.

- **Author:** [umlx5h](https://github.com/umlx5h)
- **Platforms:** Windows, Linux and macOS, on x64 and Arm64, published with Native AOT
- **Licence:** GPL-3.0
- **How it uses LeanCorpus:** full-text search over the dictionary, with wildcards, filters and spelling suggestions.

## Foodblog

[Foodblog](https://github.com/FreeApophis/Foodblog) is the German-language recipe site behind [foodblog.ch](https://foodblog.ch), written in functional-style C#.

- **Author:** [FreeApophis](https://github.com/FreeApophis)
- **How it uses LeanCorpus:** one search over articles, recipes, ingredients and pages. Matches in a title count for more, and matching words are highlighted.

## Chaos

[Chaos](https://github.com/dodyg/chaos) is a personal planner for Windows that works without an account or a network. It also reads RSS feeds.

- **Author:** [dodyg](https://github.com/dodyg)
- **Licence:** MIT
- **How it uses LeanCorpus:** full-text search over the articles in your feeds, with an index that stays on your computer.

## Add yours

Have you built something with LeanCorpus? [Open an issue](https://github.com/jordansrowles/LeanCorpus/issues) with a link and a sentence about how it uses LeanCorpus.
