; Gerris highlight queries for the bash grammar.
(comment) @comment
(string) @string
(raw_string) @string
(ansi_c_string) @string
(string_content) @string
(number) @number
(variable_name) @variable
(simple_expansion) @variable
(expansion) @variable
(command_name (word) @function)
["if" "then" "else" "elif" "fi" "for" "while" "until" "do" "done" "case" "esac" "in" "select" "function" "local" "export" "declare" "readonly" "unset"] @keyword
["(" ")" "[" "]" "{" "}"] @punctuation.bracket
[";" "|" "&&" "||"] @operator
