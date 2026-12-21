; Gerris highlight queries for the python grammar.
(identifier) @variable
(comment) @comment
(string) @string
(escape_sequence) @string.escape
(integer) @number
(float) @number
[(true) (false) (none)] @constant
((identifier) @variable.builtin (#eq? @variable.builtin "self"))
(function_definition name: (identifier) @function)
(call function: (identifier) @function)
(class_definition name: (identifier) @type)
(attribute attribute: (identifier) @property)
(keyword_argument name: (identifier) @property)
(decorator) @attribute
["def" "class" "return" "if" "elif" "else" "for" "while" "in" "import" "from" "as" "with" "try" "except" "finally" "raise" "lambda" "yield" "pass" "break" "continue" "and" "or" "not" "is" "global" "nonlocal" "async" "await"] @keyword
["(" ")" "[" "]" "{" "}"] @punctuation.bracket
[":" "," "."] @punctuation.delimiter
["=" "+" "-" "*" "/" "==" "!=" "<" ">" "<=" ">="] @operator
