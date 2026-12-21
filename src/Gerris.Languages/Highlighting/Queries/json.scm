; Gerris highlight queries for the json grammar.
(string) @string
(pair key: (string) @property)
(escape_sequence) @string.escape
(number) @number
[(true) (false) (null)] @constant
(comment) @comment
["{" "}" "[" "]"] @punctuation.bracket
["," ":"] @punctuation.delimiter
