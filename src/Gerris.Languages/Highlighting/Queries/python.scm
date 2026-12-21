; Gerris highlight queries for the python grammar.
(identifier) @variable
(comment) @comment
(string) @string
(escape_sequence) @string.escape
(integer) @number
(float) @number
[(true) (false) (none)] @constant
(function_definition name: (identifier) @function)
(class_definition name: (identifier) @type)
(call function: (identifier) @function)
(call function: (attribute attribute: (identifier) @function))
(attribute attribute: (identifier) @property)
(decorator (identifier) @function)
(type (identifier) @type)
(class_definition superclasses: (argument_list (identifier) @type))
["and" "as" "assert" "async" "await" "break" "case" "class" "continue" "def" "del" "elif" "else" "except"
 "finally" "for" "from" "global" "if" "import" "in" "is" "lambda" "match" "nonlocal" "not" "or" "pass" "raise"
 "return" "try" "type" "while" "with" "yield"] @keyword
["(" ")" "[" "]" "{" "}"] @punctuation.bracket
[":" "," "."] @punctuation.delimiter
["=" "+" "-" "*" "/" "==" "!=" "<" ">" "->"] @operator
