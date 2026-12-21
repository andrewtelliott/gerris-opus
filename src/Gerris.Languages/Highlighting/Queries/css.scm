; Gerris highlight queries for the css grammar.
(comment) @comment
(string_value) @string
(integer_value) @number
(float_value) @number
(color_value) @constant
(tag_name) @tag
(class_selector (class_name) @type)
(id_selector (id_name) @type)
(property_name) @property
(feature_name) @property
(function_name) @function
(at_keyword) @keyword
["@media" "@import" "@keyframes"] @keyword
(important) @keyword
["{" "}" "(" ")" "[" "]"] @punctuation.bracket
[";" ":" ","] @punctuation.delimiter
